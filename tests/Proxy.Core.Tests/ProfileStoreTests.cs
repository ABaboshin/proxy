using System.Text.Json;
using Proxy.Core;

namespace Proxy.Core.Tests;

public sealed class ProfileStoreTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"proxy-profiles-{Guid.NewGuid():N}.json");
    private static SshProfile Profile(string name) =>
        new(name, "example.com", 22, "user", "SHA256:" + new string('A', 43));

    [Fact]
    public async Task SavesAndLoadsMultipleProfiles()
    {
        var store = new ProfileStore(_path);
        SshProfile[] expected = [Profile("One"), Profile("Two") with { RelayPort = 1234 }];
        await store.SaveAsync(expected);

        Assert.Equal(expected, await store.LoadAsync());
    }

    [Fact]
    public async Task MissingFileStartsWithNoProfiles()
    {
        Assert.Empty(await new ProfileStore(_path).LoadAsync());
    }

    [Fact]
    public async Task RejectsDuplicatesWithoutOverwritingExistingProfiles()
    {
        var store = new ProfileStore(_path);
        await store.SaveAsync([Profile("original")]);

        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAsync([Profile("one"), Profile("ONE")]));
        Assert.Equal([Profile("original")], await store.LoadAsync());
    }

    [Fact]
    public async Task RejectsInvalidProfileFile()
    {
        await File.WriteAllTextAsync(_path, "[null]");

        await Assert.ThrowsAsync<JsonException>(() => new ProfileStore(_path).LoadAsync());
    }

    public void Dispose() => File.Delete(_path);
}
