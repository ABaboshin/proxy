using Proxy.Core;

namespace Proxy.Core.Tests;

public class RelayLatencyProbeTests
{
    [Fact]
    public async Task SendsVlessRequestToTheRemoteLoopbackSshPort()
    {
        using var stream = new TestStream([0, 0]);
        await RelayLatencyProbe.ExchangeAsync(
            stream, Guid.Parse("aabbccdd-1122-3344-5566-778899aabbcc"), 2222, CancellationToken.None);

        Assert.Equal(
            Convert.FromHexString("00aabbccdd112233445566778899aabbcc000108ae017f000001"),
            stream.Written);
    }

    [Fact]
    public async Task RejectsInvalidVlessResponse()
    {
        using var stream = new TestStream([1, 0]);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            RelayLatencyProbe.ExchangeAsync(stream, Guid.NewGuid(), 22, CancellationToken.None));
    }

    [Fact]
    public async Task RejectsTruncatedVlessResponse()
    {
        using var stream = new TestStream([0, 2, 1]);
        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            RelayLatencyProbe.ExchangeAsync(stream, Guid.NewGuid(), 22, CancellationToken.None));
    }

    private sealed class TestStream(byte[] response) : Stream
    {
        private readonly MemoryStream _input = new(response);
        private readonly MemoryStream _output = new();
        public byte[] Written => _output.ToArray();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _output.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _input.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) => _output.Write(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _input.ReadAsync(buffer, cancellationToken);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            _output.WriteAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _input.Dispose();
                _output.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
