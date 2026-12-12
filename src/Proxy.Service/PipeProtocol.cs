using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Proxy.Service;

internal static class PipeProtocol
{
    internal const string PipeName = "Proxy.Service.v1";
    private const int MaximumMessageBytes = 524288;
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32
    };

    internal static async Task<T> ReadAsync<T>(Stream stream, CancellationToken token)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > MaximumMessageBytes)
            throw new InvalidDataException("Invalid service message length.");
        var bytes = new byte[length];
        try
        {
            await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            return JsonSerializer.Deserialize<T>(bytes, Options) ??
                throw new JsonException("The service message must not be null.");
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static async Task WriteAsync<T>(Stream stream, T value, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Options);
        try
        {
            if (bytes.Length > MaximumMessageBytes)
                throw new InvalidDataException("Service message is too large.");
            var header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
            await stream.WriteAsync(header, token).ConfigureAwait(false);
            await stream.WriteAsync(bytes, token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
