using System.Diagnostics;
using System.Security.Cryptography;
using Proxy.Core;
using Proxy.Service;

namespace Proxy.Tray;

internal sealed class VncViewerForm : Form
{
    private readonly ComboBox _profiles = new() { DropDownStyle = ComboBoxStyle.DropDownList, DisplayMember = nameof(ClientProfile.Name), Width = 360 };
    private readonly NumericUpDown _port = new() { Maximum = 65535, Width = 140 };
    private readonly TextBox _password = new() { UseSystemPasswordChar = true, Width = 360 };
    private readonly TextBox _passphrase = new() { UseSystemPasswordChar = true, Width = 360 };
    private readonly TextBox _keyPath = new() { Width = 360 };
    private readonly Button _connect = new() { Text = "Подключиться", AutoSize = true, Enabled = false };
    private readonly Label _status = new() { Text = "Загрузка профилей...", AutoSize = true, MaximumSize = new Size(480, 0) };
    private CancellationTokenSource? _connection;
    private bool _running;

    internal VncViewerForm()
    {
        Text = "Proxy — удалённый VNC";
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(540, 430);
        var layout = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(16), AutoScroll = true };
        void Field(string title, Control control)
        {
            layout.Controls.Add(new Label { Text = title, AutoSize = true });
            layout.Controls.Add(control);
        }
        Field("Профиль SSH-сервера", _profiles);
        Field("Обратный VNC-порт из журнала/меню подключённого клиента", _port);
        Field("Пароль SSH (пусто — из профиля)", _password);
        Field("Файл SSH-ключа (для входа по ключу)", _keyPath);
        var browse = new Button { Text = "Выбрать файл ключа...", AutoSize = true };
        browse.Click += (_, _) =>
        {
            using var dialog = new OpenFileDialog { Title = "Закрытый SSH-ключ", CheckFileExists = true };
            if (dialog.ShowDialog(this) == DialogResult.OK) _keyPath.Text = dialog.FileName;
        };
        layout.Controls.Add(browse);
        Field("Пароль ключа (пусто — из профиля)", _passphrase);
        layout.Controls.Add(_connect);
        layout.Controls.Add(_status);
        Controls.Add(layout);
        _profiles.SelectedIndexChanged += (_, _) =>
        {
            if (_profiles.SelectedItem is ClientProfile profile)
            {
                _keyPath.Text = profile.PrivateKeyPath ?? "";
                _password.Clear();
                _passphrase.Clear();
            }
        };
        _connect.Click += async (_, _) =>
        {
            if (_running) _connection?.Cancel();
            else await ConnectAsync();
        };
        FormClosing += (_, _) => _connection?.Cancel();
        Shown += async (_, _) =>
        {
            try
            {
                var saved = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Proxy", "profiles.json");
                var path = File.Exists(saved) ? saved : Path.Combine(AppContext.BaseDirectory, "connection.json");
                foreach (var profile in await ClientProfileStore.ReadAsync(path))
                    _profiles.Items.Add(profile);
                if (_profiles.Items.Count == 0)
                    throw new InvalidDataException("Нет профилей SSH. Добавьте профиль в Proxy.");
                _profiles.SelectedIndex = 0;
                _connect.Enabled = true;
                _status.Text = "Откройте сеанс Proxy на клиентском ПК и укажите выделенный ему VNC-порт.";
            }
            catch (Exception error) { MainForm.ShowError("Не удалось загрузить профили", error); }
        };
    }

    private async Task ConnectAsync()
    {
        byte[]? key = null;
        using var cancellation = new CancellationTokenSource();
        _connection = cancellation;
        _running = true;
        _profiles.Enabled = _port.Enabled = _keyPath.Enabled = false;
        _connect.Text = "Отключить";
        try
        {
            if (_profiles.SelectedItem is not ClientProfile selected || _port.Value == 0)
                throw new ArgumentException("Выберите профиль и введите обратный VNC-порт подключённого клиента.");
            var executable = Path.Combine(AppContext.BaseDirectory, "vnc", "vncviewer.exe");
            if (!File.Exists(executable))
                throw new FileNotFoundException("Не найден комплектный просмотрщик UltraVNC. Переустановите Proxy.", executable);
            var profile = selected with { PrivateKeyPath = _keyPath.Text };
            key = await profile.ReadPrivateKeyAsync();
            var supplied = profile.CreateCredentials(key, _password.Text, _passphrase.Text);
            using var privateKey = supplied.Kind == AuthenticationKind.PrivateKey
                ? new PrivateKeyDataCredentials(supplied.PrivateKey!, supplied.Passphrase) : null;
            SshCredentials credentials = privateKey is null ? new PasswordCredentials(supplied.Password!) : privateKey;
            _status.Text = "Подключение SSH и проверка ключа сервера...";
            using var tunnel = await SshTunnel.ConnectAsync(profile.ToSshProfile() with { RelayPort = (int)_port.Value }, credentials, cancellation.Token);
            privateKey?.Dispose();
            if (key is not null) { CryptographicOperations.ZeroMemory(key); key = null; }
            _password.Clear();
            _passphrase.Clear();
            using var job = new WindowsProcessJob();
            var start = new ProcessStartInfo(executable) { UseShellExecute = false };
            start.ArgumentList.Add($"127.0.0.1::{tunnel.LocalPort}");
            using var viewer = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить просмотрщик VNC.");
            job.Add(viewer);
            _status.Text = "Просмотрщик открыт. Закройте его или нажмите «Отключить» для завершения.";
            var exited = viewer.WaitForExitAsync(cancellation.Token);
            while (!exited.IsCompleted)
            {
                await Task.WhenAny(exited, Task.Delay(1000, cancellation.Token));
                cancellation.Token.ThrowIfCancellationRequested();
                if (!tunnel.IsConnected)
                    throw new IOException("SSH-соединение потеряно; просмотрщик закрывается.");
            }
            await exited;
            if (viewer.ExitCode != 0)
                throw new InvalidOperationException($"Просмотрщик VNC завершился с кодом {viewer.ExitCode}.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!IsDisposed) MainForm.ShowError("Не удалось подключиться к VNC", error);
        }
        finally
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
            _connection = null;
            _running = false;
            if (!IsDisposed)
            {
                _password.Clear();
                _passphrase.Clear();
                _profiles.Enabled = _port.Enabled = _keyPath.Enabled = true;
                _connect.Text = "Подключиться";
                _status.Text = "VNC отключён.";
            }
        }
    }
}
