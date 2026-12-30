using System.Text.Json;
using System.Text.Json.Nodes;
using Proxy.Service;
using Proxy.Tray;

namespace Proxy.Core.Tests;

public sealed class ClientProfileStoreTests : IDisposable
{
    private readonly string _seed = Path.Combine(Path.GetTempPath(), $"proxy-seed-{Guid.NewGuid():N}.json");
    private readonly string _user = Path.Combine(Path.GetTempPath(), $"proxy-user-{Guid.NewGuid():N}.json");

    [Fact]
    public void TrayEntryPointUsesSingleThreadedApartment()
    {
        var entryPoint = typeof(ClientProfile).Assembly.EntryPoint;
        Assert.NotNull(entryPoint);
        Assert.True(Attribute.IsDefined(entryPoint, typeof(STAThreadAttribute)));
    }

    [Fact]
    public void WithoutVpnProfileValidationIgnoresOnlyUnusedRoutingFields()
    {
        var profile = Profile("SSH") with
        {
            RelayPort = 0, RelayUserId = Guid.Empty, Ipv4Address = "", Ipv6Address = "", DnsServer = ""
        };
        profile.Validate(withoutVpn: true);
        Assert.Throws<ArgumentOutOfRangeException>(() => profile.Validate());
        Assert.Throws<ArgumentException>(() => (profile with { Username = "" }).Validate(withoutVpn: true));
        Assert.Throws<ArgumentException>(() => (profile with { HostKeyFingerprint = "" }).Validate(withoutVpn: true));
    }

    [Fact]
    public async Task CopiesInitialProfilesOnlyOnFirstRun()
    {
        var seed = new ClientProfileStore(_seed);
        var user = new ClientProfileStore(_user);
        await seed.SaveAsync([Profile("Первый")]);
        Assert.Equal("Первый", Assert.Single(await user.LoadAsync(_seed)).Name);
        await user.SaveAsync([Profile("Изменённый")]);
        await seed.SaveAsync([Profile("Новый пакет")]);
        Assert.Equal("Изменённый", Assert.Single(await user.LoadAsync(_seed)).Name);
    }

    [Fact]
    public async Task ReloadReplacesSavedProfilesFromConfigurationWithoutAnInstallationChange()
    {
        var seed = new ClientProfileStore(_seed);
        var user = new ClientProfileStore(_user);
        await seed.SaveAsync([Profile("Первый")]);
        await user.LoadAsync(_seed, "install-1");
        await user.SaveAsync([Profile("Изменённый"), Profile("Дополнительный")]);
        var updated = Profile("Обновлённый") with { Host = "updated.example.com", Password = "updated password" };
        await seed.SaveAsync([updated]);

        Assert.Equal(updated, Assert.Single(await user.ReloadAsync(_seed, "install-1")));
        Assert.Equal(updated, Assert.Single(await ClientProfileStore.ReadAsync(_user)));
        await user.SaveAsync([updated with { Name = "После обновления" }]);
        Assert.Equal("После обновления",
            Assert.Single(await new ClientProfileStore(_user).LoadAsync(_seed, "install-1")).Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedReloadPreservesSavedProfilesAndInstallationIdentity(bool missingFile)
    {
        var seed = new ClientProfileStore(_seed);
        var user = new ClientProfileStore(_user);
        var original = Profile("Сохранённый");
        await seed.SaveAsync([original]);
        await user.LoadAsync(_seed, "install-1");
        if (missingFile)
            File.Delete(_seed);
        else
            await File.WriteAllTextAsync(_seed, """{"profiles":[],"unexpected":true}""");

        if (missingFile)
            await Assert.ThrowsAsync<FileNotFoundException>(() => user.ReloadAsync(_seed, "install-2"));
        else
            await Assert.ThrowsAsync<JsonException>(() => user.ReloadAsync(_seed, "install-2"));
        Assert.Equal(original, Assert.Single(await ClientProfileStore.ReadAsync(_user)));
        await user.SaveAsync([original with { Name = "После ошибки" }]);
        Assert.Equal("После ошибки",
            Assert.Single(await new ClientProfileStore(_user).LoadAsync(_seed, "install-1")).Name);
    }

    [Fact]
    public async Task NewInstallationReplacesProfilesButPreservesSubsequentEdits()
    {
        var seed = new ClientProfileStore(_seed);
        var user = new ClientProfileStore(_user);
        await seed.SaveAsync([Profile("Комплект") with { Password = "new password" }]);
        await user.SaveAsync([Profile("Старый") with { Password = "old password" }, Profile("Дополнительный")]);

        var installed = Assert.Single(await user.LoadAsync(_seed, "install-1"));
        Assert.Equal("Комплект", installed.Name);
        Assert.Equal("new password", installed.Password);
        await user.SaveAsync([installed with { Name = "Изменённый" }]);
        Assert.Equal("Изменённый", Assert.Single(await new ClientProfileStore(_user).LoadAsync(_seed, "install-1")).Name);

        await seed.SaveAsync([Profile("Обновлённый")]);
        Assert.Equal("Обновлённый", Assert.Single(await new ClientProfileStore(_user).LoadAsync(_seed, "install-2")).Name);
    }

    [Fact]
    public async Task InvalidBundleDoesNotOverwriteSavedProfiles()
    {
        var user = new ClientProfileStore(_user);
        await user.SaveAsync([Profile("Сохранённый")]);
        await File.WriteAllTextAsync(_seed, """{"profiles":[],"unexpected":true}""");

        await Assert.ThrowsAsync<JsonException>(() => user.LoadAsync(_seed, "install-1"));
        Assert.Equal("Сохранённый", Assert.Single(await ClientProfileStore.ReadAsync(_user)).Name);
    }

    [Fact]
    public async Task RejectsUnknownPropertiesAndDuplicateNames()
    {
        var user = new ClientProfileStore(_user);
        await Assert.ThrowsAsync<ArgumentException>(() => user.SaveAsync([Profile("Один"), Profile("ОДИН")]));
        await File.WriteAllTextAsync(_seed, """{"profiles":[],"password":"secret"}""");
        await Assert.ThrowsAsync<JsonException>(() => ClientProfileStore.ReadAsync(_seed));
    }

    [Fact]
    public async Task SavedCredentialsAreCopiedAndRetainedInUserProfiles()
    {
        var seed = new ClientProfileStore(_seed);
        var user = new ClientProfileStore(_user);
        var profile = Profile("Первый") with { Password = "ssh secret", Passphrase = "key secret" };
        await seed.SaveAsync([profile]);

        var loaded = Assert.Single(await user.LoadAsync(_seed));
        Assert.Equal("ssh secret", loaded.Password);
        Assert.Equal("key secret", loaded.Passphrase);
        await user.SaveAsync([loaded with { Host = "changed.example.com" }]);
        var saved = Assert.Single(await ClientProfileStore.ReadAsync(_user));
        Assert.Equal("ssh secret", saved.Password);
        Assert.Equal("key secret", saved.Passphrase);
        Assert.DoesNotContain("ssh secret", saved.ToString());
        Assert.DoesNotContain("key secret", saved.ToString());
    }

    [Fact]
    public async Task OlderProfilesWithoutCredentialsRemainValid()
    {
        var store = new ClientProfileStore(_seed);
        await store.SaveAsync([Profile("Старый")]);
        var json = JsonNode.Parse(await File.ReadAllTextAsync(_seed))!;
        var savedProfile = json["profiles"]![0]!.AsObject();
        Assert.True(savedProfile.Remove("password"));
        Assert.True(savedProfile.Remove("passphrase"));
        await File.WriteAllTextAsync(_seed, json.ToJsonString());
        var loaded = Assert.Single(await ClientProfileStore.ReadAsync(_seed));
        Assert.Null(loaded.Password);
        Assert.Null(loaded.Passphrase);
    }

    [Fact]
    public void SavedCredentialsAreUsedUnlessTemporarilyOverridden()
    {
        var profile = Profile("Первый") with { Password = "saved password", Passphrase = "saved passphrase" };
        Assert.Equal("saved password", profile.CreateCredentials(null, "", "").Password);
        Assert.Equal("temporary", profile.CreateCredentials(null, "temporary", "").Password);
        Assert.Throws<ArgumentException>(() => (profile with { Password = null }).CreateCredentials(null, "", ""));

        var keyProfile = profile with { Authentication = AuthenticationKind.PrivateKey };
        byte[] key = [1, 2, 3];
        Assert.Equal("saved passphrase", keyProfile.CreateCredentials(key, "", "").Passphrase);
        Assert.Equal("temporary", keyProfile.CreateCredentials(key, "", "temporary").Passphrase);
        Assert.Null((keyProfile with { Passphrase = null }).CreateCredentials(key, "", "").Passphrase);
        Assert.Null((keyProfile with { Passphrase = "" }).CreateCredentials(key, "", "").Passphrase);
        Assert.Throws<ArgumentException>(() => keyProfile.CreateCredentials(null, "", ""));
    }

    [Fact]
    public async Task KeyProfileCanBeProvisionedBeforeTheUserSelectsAKeyFile()
    {
        var store = new ClientProfileStore(_user);
        await store.SaveAsync([Profile("Ключ") with { Authentication = AuthenticationKind.PrivateKey, PrivateKeyPath = null }]);
        Assert.Null(Assert.Single(await ClientProfileStore.ReadAsync(_user)).PrivateKeyPath);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(262144)]
    [InlineData(262145)]
    public async Task SharedPrivateKeyLoaderPreservesFileSizeLimits(int length)
    {
        await File.WriteAllBytesAsync(_seed, new byte[length]);
        var profile = Profile("Ключ") with { Authentication = AuthenticationKind.PrivateKey, PrivateKeyPath = _seed };
        if (length == 262144)
            Assert.Equal(length, (await profile.ReadPrivateKeyAsync())!.Length);
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => profile.ReadPrivateKeyAsync());
    }

    [Fact]
    public async Task Ipv4OnlyPersistsAndLegacyProfilesDefaultToDualStack()
    {
        var store = new ClientProfileStore(_seed);
        await store.SaveAsync([Profile("IPv4") with { Ipv4Only = true }]);
        Assert.True(Assert.Single(await ClientProfileStore.ReadAsync(_seed)).Ipv4Only);

        var json = JsonNode.Parse(await File.ReadAllTextAsync(_seed))!;
        Assert.True(json["profiles"]![0]!.AsObject().Remove("ipv4Only"));
        await File.WriteAllTextAsync(_seed, json.ToJsonString());
        Assert.False(Assert.Single(await ClientProfileStore.ReadAsync(_seed)).Ipv4Only);
    }

    private static ClientProfile Profile(string name) =>
        new(name, "example.com", 22, "user", "SHA256:" + new string('A', 43), 18080,
            Guid.NewGuid(), AuthenticationKind.Password, null, "172.29.0.1/30", "fd00:1234::1/126", "1.1.1.1");

    public void Dispose()
    {
        File.Delete(_seed);
        File.Delete(_user);
    }
}
