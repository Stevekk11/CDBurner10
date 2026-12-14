using CDBurner10.Core.Burning;
using CDBurner10.Core.Ripping;

namespace CDBurner10.Tests;

public sealed class BufferedRipStreamTests
{
    [Fact]
    public void WriteAndComplete_PreservesAllBytesAndDrainsBufferToZero()
    {
        using var inner = new MemoryStream();
        using var buffered = new BufferedRipStream(
            inner,
            capacityBytes: 256 * 1024,
            resumeThresholdRatio: 0.75,
            leaveOpen: true);

        byte[] payload = new byte[512 * 1024 + 123];
        Random.Shared.NextBytes(payload);

        for (int off = 0; off < payload.Length; off += 32 * 1024)
        {
            int len = Math.Min(32 * 1024, payload.Length - off);
            buffered.Write(payload, off, len);
        }

        buffered.Complete();

        Assert.Equal(0, buffered.BufferPercent);
        Assert.Equal(payload, inner.ToArray());
    }

    [Fact]
    public async Task Write_TracksFillPercentUpTo100AndResumesAfterDrain()
    {
        using var allowWrite = new ManualResetEventSlim(false);
        using var firstWriteEntered = new ManualResetEventSlim(false);
        using var inner = new GatedMemoryStream(allowWrite, firstWriteEntered);

        using var buffered = new BufferedRipStream(
            inner,
            capacityBytes: 256 * 1024,
            resumeThresholdRatio: 0.75,
            leaveOpen: true);

        byte[] block = new byte[64 * 1024];
        Array.Fill(block, (byte)0x5A);

        // First write wakes consumer (and holds 64 KB while gated in Write);
        // next 3 writes fill the remaining 192 KB of the 256 KB buffer to 100%.
        buffered.Write(block, 0, block.Length);
        Assert.True(firstWriteEntered.Wait(TimeSpan.FromSeconds(5)));

        for (int i = 0; i < 3; i++)
            buffered.Write(block, 0, block.Length);

        Assert.Equal(100, buffered.BufferPercent);

        // Next write must block on full buffer until consumer is allowed to drain.
        var blockedWriteTask = Task.Run(() => buffered.Write(block, 0, block.Length));
        await Task.Delay(50);
        Assert.False(blockedWriteTask.IsCompleted);

        allowWrite.Set();
        await blockedWriteTask.WaitAsync(TimeSpan.FromSeconds(5));
        buffered.Complete();

        Assert.Equal(0, buffered.BufferPercent);
        Assert.Equal(5 * block.Length, inner.ToArray().Length);
    }

    [Fact]
    public void WriteOrComplete_PropagatesConsumerFailure()
    {
        using var inner = new FailingWriteStream();
        using var buffered = new BufferedRipStream(inner, capacityBytes: 128 * 1024, leaveOpen: true);

        var data = new byte[64 * 1024];
        Assert.ThrowsAny<IOException>(() =>
        {
            for (int i = 0; i < 10; i++)
            {
                buffered.Write(data, 0, data.Length);
                Thread.Sleep(20);
            }
            buffered.Complete();
        });
    }

    private sealed class GatedMemoryStream(ManualResetEventSlim allowWrite, ManualResetEventSlim firstWriteEntered) : Stream
    {
        private readonly MemoryStream _ms = new();

        public byte[] ToArray() => _ms.ToArray();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _ms.Length;
        public override long Position { get => _ms.Position; set => throw new NotSupportedException(); }
        public override void Flush() => _ms.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            firstWriteEntered.Set();
            allowWrite.Wait();
            _ms.Write(buffer, offset, count);
        }
    }

    private sealed class FailingWriteStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("Broken pipe");
    }
}
