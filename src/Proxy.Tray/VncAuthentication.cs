using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Proxy.Tray;

internal static class VncAuthentication
{
    private static readonly byte[] Version = "RFB 003.008\n"u8.ToArray();

    internal static byte[] EncryptPassword(string password) =>
        Encrypt(Encoding.ASCII.GetBytes(password), [23, 82, 107, 6, 35, 78, 88, 7]);

    private static byte[] Encrypt(byte[] bytes, byte[] key)
    {
        for (var index = 0; index < key.Length; index++)
        {
            var value = key[index];
            var reversed = 0;
            for (var bit = 0; bit < 8; bit++)
                reversed = (reversed << 1) | ((value >> bit) & 1);
            key[index] = (byte)reversed;
        }
        using var des = DES.Create();
        des.Key = key;
        return des.EncryptEcb(bytes, PaddingMode.None);
    }

    internal static async Task AuthenticateBackendAsync(Stream backend, string password, CancellationToken token)
    {
        var version = new byte[12];
        await backend.ReadExactlyAsync(version, token).ConfigureAwait(false);
        if (!version.AsSpan().SequenceEqual(Version))
            throw new InvalidDataException("The bundled VNC server must support RFB 3.8.");
        await backend.WriteAsync(Version, token).ConfigureAwait(false);
        var count = new byte[1];
        await backend.ReadExactlyAsync(count, token).ConfigureAwait(false);
        if (count[0] is 0 or > 32)
            throw new InvalidDataException("Invalid VNC security negotiation.");
        var methods = new byte[count[0]];
        await backend.ReadExactlyAsync(methods, token).ConfigureAwait(false);
        if (!methods.Contains((byte)2))
            throw new InvalidDataException("The local VNC server did not require its private session password.");
        await backend.WriteAsync(new byte[] { 2 }, token).ConfigureAwait(false);
        var challenge = new byte[16];
        await backend.ReadExactlyAsync(challenge, token).ConfigureAwait(false);
        await backend.WriteAsync(Encrypt(challenge, Encoding.ASCII.GetBytes(password)), token).ConfigureAwait(false);
        var result = new byte[4];
        await backend.ReadExactlyAsync(result, token).ConfigureAwait(false);
        if (BinaryPrimitives.ReadUInt32BigEndian(result) != 0)
            throw new UnauthorizedAccessException("The local VNC server rejected its session password.");
    }

    internal static async Task AcceptTrustedViewerAsync(Stream viewer, CancellationToken token)
    {
        await viewer.WriteAsync(Version, token).ConfigureAwait(false);
        var version = new byte[12];
        await viewer.ReadExactlyAsync(version, token).ConfigureAwait(false);
        if (!version.AsSpan().SequenceEqual(Version))
            throw new InvalidDataException("The viewer must support RFB 3.8.");
        await viewer.WriteAsync(new byte[] { 1, 1 }, token).ConfigureAwait(false);
        var choice = new byte[1];
        await viewer.ReadExactlyAsync(choice, token).ConfigureAwait(false);
        if (choice[0] != 1)
            throw new InvalidDataException("Invalid VNC security selection.");
        await viewer.WriteAsync(new byte[4], token).ConfigureAwait(false);
    }
}
