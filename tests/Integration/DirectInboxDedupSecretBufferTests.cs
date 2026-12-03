using System.Runtime.InteropServices;
using System.Text;
using Platform.Infrastructure.Secrets;
using Xunit;

namespace Integration;

public sealed class DirectInboxDedupSecretBufferTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Secret_response_buffer_is_cleared_on_success_failure_and_cancellation(int outcome)
    {
        var key = Enumerable.Repeat((byte)37, 32).ToArray();
        var json = Encoding.UTF8.GetBytes($"{{\"data\":{{\"metadata\":{{\"version\":1}},\"data\":{{\"value\":\"{Convert.ToBase64String(key)}\"}}}}}}");
        using var stream = new ProbeStream(json, outcome);
        if (outcome == 0) Assert.Equal(key, await DirectInboxDedupOpenBao.ReadSecretAsync(stream, default));
        if (outcome == 1) await Assert.ThrowsAsync<IOException>(() => DirectInboxDedupOpenBao.ReadSecretAsync(stream, default));
        if (outcome == 2) await Assert.ThrowsAsync<OperationCanceledException>(() => DirectInboxDedupOpenBao.ReadSecretAsync(stream, default));
        Assert.NotNull(stream.Captured);
        Assert.All(stream.Captured!, value => Assert.Equal(0, value));
    }

    private sealed class ProbeStream(byte[] payload, int outcome) : Stream
    {
        private int count;
        internal byte[]? Captured;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (count++ == 0)
            {
                Assert.True(MemoryMarshal.TryGetArray((ReadOnlyMemory<byte>)buffer, out var segment));
                Captured = segment.Array;
                payload.CopyTo(buffer);
                return ValueTask.FromResult(payload.Length);
            }
            if (outcome == 1) throw new IOException();
            if (outcome == 2) throw new OperationCanceledException();
            return ValueTask.FromResult(0);
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
