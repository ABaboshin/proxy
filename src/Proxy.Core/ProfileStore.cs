using System.Text.Json;

namespace Proxy.Core;

public sealed class ProfileStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ProfileStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
    }

    public async Task<IReadOnlyList<SshProfile>> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            FileStream stream;
            try
            {
                stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
            }
            catch (FileNotFoundException)
            {
                return Array.Empty<SshProfile>();
            }
            catch (DirectoryNotFoundException)
            {
                return Array.Empty<SshProfile>();
            }

            await using (stream.ConfigureAwait(false))
            {
                var profiles = await JsonSerializer.DeserializeAsync<List<SshProfile>>(
                    stream, JsonOptions, cancellationToken).ConfigureAwait(false)
                    ?? throw new JsonException("The profile file must contain an array.");
                Validate(profiles);
                return profiles;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(IEnumerable<SshProfile> profiles, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        var snapshot = profiles.ToArray();
        Validate(snapshot);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = Path.GetDirectoryName(_path)!;
            Directory.CreateDirectory(directory);
            var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(_path)}.{Guid.NewGuid():N}.tmp");
            var temporaryFileCreated = false;
            try
            {
                await using (var stream = new FileStream(
                    temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
                {
                    temporaryFileCreated = true;
                    await JsonSerializer.SerializeAsync(stream, snapshot, JsonOptions, cancellationToken)
                        .ConfigureAwait(false);
                }

                cancellationToken.ThrowIfCancellationRequested();
                File.Move(temporaryPath, _path, overwrite: true);
                temporaryFileCreated = false;
            }
            finally
            {
                if (temporaryFileCreated)
                    File.Delete(temporaryPath);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void Validate(IEnumerable<SshProfile> profiles)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in profiles)
        {
            if (profile is null)
                throw new JsonException("A profile must not be null.");
            profile.Validate();
            if (!names.Add(profile.Name))
                throw new ArgumentException($"Duplicate profile name: {profile.Name}");
        }
    }
}
