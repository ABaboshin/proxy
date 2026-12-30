using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Proxy.Core;
using Proxy.Service;

namespace Proxy.Tray;

public sealed record ClientProfile(
    string Name, string Host, int Port, string Username, string HostKeyFingerprint,
    int RelayPort, Guid RelayUserId, AuthenticationKind Authentication,
    string? PrivateKeyPath, string Ipv4Address, string Ipv6Address, string DnsServer,
    string? Password = null, string? Passphrase = null, bool Ipv4Only = false)
{
    public SshProfile ToSshProfile() => new(Name, Host, Port, Username, HostKeyFingerprint, RelayPort);

    internal async Task<byte[]?> ReadPrivateKeyAsync()
    {
        if (Authentication != AuthenticationKind.PrivateKey)
            return null;
        if (string.IsNullOrWhiteSpace(PrivateKeyPath))
            throw new ArgumentException("Выберите файл закрытого SSH-ключа.");
        await using var stream = new FileStream(PrivateKeyPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
        if (stream.Length is <= 0 or > 262144)
            throw new InvalidDataException("Размер файла ключа должен быть от 1 до 262144 байт.");
        var key = new byte[checked((int)stream.Length)];
        try
        {
            await stream.ReadExactlyAsync(key).ConfigureAwait(false);
            return key;
        }
        catch
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }

    internal ConnectionCredentials CreateCredentials(byte[]? key, string? passwordOverride, string? passphraseOverride)
    {
        if (Authentication == AuthenticationKind.PrivateKey)
        {
            if (key is null || key.Length == 0)
                throw new ArgumentException("Выберите файл закрытого SSH-ключа.");
            var passphrase = string.IsNullOrEmpty(passphraseOverride) ? Passphrase : passphraseOverride;
            if (string.IsNullOrEmpty(passphrase))
                passphrase = null;
            return new(AuthenticationKind.PrivateKey, PrivateKey: key, Passphrase: passphrase);
        }

        var password = string.IsNullOrEmpty(passwordOverride) ? Password : passwordOverride;
        if (string.IsNullOrEmpty(password))
            throw new ArgumentException("Введите пароль SSH.");
        return new(AuthenticationKind.Password, Password: password);
    }

    public override string ToString() => $"ClientProfile {{ Name = {Name} }}";

    public void Validate(bool withoutVpn = false)
    {
        ToSshProfile().Validate(requireRelay: !withoutVpn);
        if (!Enum.IsDefined(Authentication))
            throw new ArgumentException("Неизвестный способ входа.");
        if (!string.IsNullOrWhiteSpace(PrivateKeyPath) && !Path.IsPathFullyQualified(PrivateKeyPath))
            throw new ArgumentException("Путь к закрытому ключу должен быть абсолютным.");
        if (!withoutVpn)
            _ = new SingBoxConfiguration("Proxy Tunnel", Ipv4Address, Ipv6Address, IPAddress.Parse("192.0.2.1"),
                [], 1, RelayUserId, IPAddress.Parse(DnsServer), Ipv4Only).ToJson();
    }
}

public sealed record ClientConfiguration(IReadOnlyList<ClientProfile> Profiles, string? InstallationId = null);

internal sealed class ClientProfileStore(string path)
{
    private string? _installationId;
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter() }
    };

    public static async Task<IReadOnlyList<ClientProfile>> ReadAsync(string path)
        => (await ReadConfigurationAsync(path)).Profiles.ToArray();

    private static async Task<ClientConfiguration> ReadConfigurationAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        var configuration = await JsonSerializer.DeserializeAsync<ClientConfiguration>(stream, Options)
            ?? throw new JsonException("Файл конфигурации пуст.");
        Validate(configuration.Profiles);
        return configuration;
    }

    public async Task<IReadOnlyList<ClientProfile>> LoadAsync(string initialPath, string? installationId = null)
    {
        if (File.Exists(path))
        {
            var saved = await ReadConfigurationAsync(path);
            if (installationId is null || saved.InstallationId == installationId)
            {
                _installationId = saved.InstallationId;
                return saved.Profiles.ToArray();
            }
        }
        return await ReloadAsync(initialPath, installationId);
    }

    public async Task<IReadOnlyList<ClientProfile>> ReloadAsync(string initialPath, string? installationId = null)
    {
        var profiles = await ReadAsync(initialPath);
        await SaveAsync(profiles, installationId);
        _installationId = installationId;
        return profiles;
    }

    public Task SaveAsync(IReadOnlyList<ClientProfile> profiles) => SaveAsync(profiles, _installationId);

    private async Task SaveAsync(IReadOnlyList<ClientProfile> profiles, string? installationId)
    {
        Validate(profiles);
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".profiles.{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
            {
                created = true;
                await JsonSerializer.SerializeAsync(stream, new ClientConfiguration(profiles, installationId), Options);
            }
            File.Move(temporary, path, overwrite: true);
            created = false;
        }
        finally
        {
            if (created)
                File.Delete(temporary);
        }
    }

    private static void Validate(IReadOnlyList<ClientProfile> profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in profiles)
        {
            if (profile is null)
                throw new JsonException("Профиль не может быть пустым.");
            profile.Validate();
            if (!names.Add(profile.Name))
                throw new ArgumentException("Имена профилей должны быть уникальными.");
        }
    }
}
