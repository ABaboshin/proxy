using System.Security.Cryptography;

namespace Proxy.Core;

public static class HostKey
{
    public static byte[] Parse(string fingerprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);
        if (!fingerprint.StartsWith("SHA256:", StringComparison.Ordinal))
            throw new FormatException("Host key fingerprint must use the OpenSSH SHA256: format.");

        var encoded = fingerprint["SHA256:".Length..];
        if (encoded.Length != 43 || encoded.Any(c =>
                !(char.IsAsciiLetterOrDigit(c) || c is '+' or '/')))
            throw new FormatException("Invalid SHA256 host key fingerprint.");

        byte[] decoded;
        try
        {
            decoded = Convert.FromBase64String(encoded + "=");
        }

        catch (FormatException ex)
        {
            throw new FormatException("Invalid SHA256 host key fingerprint.", ex);
        }

        if (decoded.Length != 32 ||
            Convert.ToBase64String(decoded).TrimEnd('=') != encoded)
            throw new FormatException("Invalid SHA256 host key fingerprint.");

        return decoded;
    }

    public static bool Matches(ReadOnlySpan<byte> hostKey, string fingerprint)
    {
        var expected = Parse(fingerprint);
        var actual = SHA256.HashData(hostKey);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}

public sealed class SshHostKeyMismatchException(Exception innerException)
    : Exception("The SSH host key does not match the configured fingerprint.", innerException);
