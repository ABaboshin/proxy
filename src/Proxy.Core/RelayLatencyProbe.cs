using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Proxy.Core;

public static class RelayLatencyProbe
{
    public static async Task<TimeSpan> MeasureAsync(
        int localForwardPort,
        Guid relayUserId,
        int remoteSshPort,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        Validate(localForwardPort, relayUserId, remoteSshPort);
        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(timeout));

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        using var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        var started = Stopwatch.GetTimestamp();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, localForwardPort, timeoutSource.Token)
                .ConfigureAwait(false);
            await ExchangeAsync(client.GetStream(), relayUserId, remoteSshPort, timeoutSource.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The relay latency probe timed out.", ex);
        }

        return Stopwatch.GetElapsedTime(started);
    }

    internal static async Task ExchangeAsync(
        Stream stream, Guid relayUserId, int remoteSshPort, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        Validate(1, relayUserId, remoteSshPort);

        var request = new byte[26];
        relayUserId.TryWriteBytes(request.AsSpan(1, 16), bigEndian: true, out _);
        request[18] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(19, 2), (ushort)remoteSshPort);
        request[21] = 1;
        request[22] = 127;
        request[25] = 1;

        await stream.WriteAsync(request, cancellationToken).ConfigureAwait(false);
        var response = new byte[2];
        await stream.ReadExactlyAsync(response, cancellationToken).ConfigureAwait(false);
        if (response[0] != 0)
            throw new InvalidDataException("The relay returned an unsupported VLESS version.");
        if (response[1] > 0)
            await stream.ReadExactlyAsync(new byte[response[1]], cancellationToken).ConfigureAwait(false);
    }

    private static void Validate(int localForwardPort, Guid relayUserId, int remoteSshPort)
    {
        if (localForwardPort is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(localForwardPort));
        if (relayUserId == Guid.Empty)
            throw new ArgumentException("The relay user ID is required.", nameof(relayUserId));
        if (remoteSshPort is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(remoteSshPort));
    }
}
