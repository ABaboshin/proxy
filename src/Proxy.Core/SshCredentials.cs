namespace Proxy.Core;

public abstract class SshCredentials
{
    private protected SshCredentials() { }
}

public sealed class PasswordCredentials : SshCredentials
{
    public PasswordCredentials(string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        Password = password;
    }

    public string Password { get; }
}

public sealed class PrivateKeyCredentials : SshCredentials
{
    public PrivateKeyCredentials(string path, string? passphrase = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Path = path;
        Passphrase = passphrase;
    }

    public string Path { get; }
    public string? Passphrase { get; }
}

public sealed class PrivateKeyDataCredentials : SshCredentials, IDisposable
{
    private readonly byte[] _data;
    private bool _disposed;

    public PrivateKeyDataCredentials(ReadOnlySpan<byte> data, string? passphrase = null)
    {
        if (data.IsEmpty)
            throw new ArgumentException("Private key data is required.", nameof(data));
        _data = data.ToArray();
        Passphrase = passphrase;
    }

    internal Stream Open()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return new MemoryStream(_data, writable: false);
    }

    internal string? Passphrase { get; }

    public void Dispose()
    {
        if (_disposed)
            return;
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(_data);
        _disposed = true;
    }
}
