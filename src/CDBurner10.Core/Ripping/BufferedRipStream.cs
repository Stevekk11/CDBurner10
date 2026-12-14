using CDBurner10.Core.Burning;
using System.Buffers;
using System.Runtime.ExceptionServices;

namespace CDBurner10.Core.Ripping;

/// <summary>
/// Bounded asynchronous producer-consumer stream buffer for optical drive ripping.
/// Decouples optical sector reads from disk writes or encoder pipes and tracks the
/// current buffer fill percentage (0..100%) to diagnose drive vs destination/encoder bottlenecks.
/// </summary>
public sealed class BufferedRipStream : Stream
{
    public const int DefaultFileBufferCapacityBytes = 16 * 1024 * 1024;
    public const int DefaultPipeBufferCapacityBytes = 32 * 1024 * 1024;
    public const int DefaultAudioBufferCapacityBytes = 4 * 1024 * 1024;

    private readonly Stream _inner;
    private readonly bool _leaveOpen;
    private readonly long _capacityBytes;
    private readonly long _resumeThresholdBytes;
    private readonly object _sync = new();
    private readonly Queue<(byte[] Buffer, int Count)> _queue = new();
    private readonly Task _consumerTask;

    private readonly CancellationToken _ct;
    private readonly CancellationTokenRegistration _ctReg;
    private long _bufferedBytes;
    private bool _throttledWaitForDrain;
    private bool _completed;
    private bool _aborted;
    private ExceptionDispatchInfo? _consumerFailure;
    private int _disposed;

    public BufferedRipStream(
        Stream inner,
        int capacityBytes = DefaultFileBufferCapacityBytes,
        double resumeThresholdRatio = 0.75,
        bool leaveOpen = true,
        CancellationToken ct = default)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        if (!inner.CanWrite)
            throw new ArgumentException("Inner stream must be writable.", nameof(inner));

        _capacityBytes = Math.Max(64 * 1024, capacityBytes);
        double clampedRatio = Math.Clamp(resumeThresholdRatio, 0.25, 0.95);
        _resumeThresholdBytes = Math.Max(32 * 1024, (long)(_capacityBytes * clampedRatio));
        _leaveOpen = leaveOpen;
        _ct = ct;
        _ctReg = ct.CanBeCanceled ? ct.Register(WakeOnCancel) : default;

        _consumerTask = Task.Factory.StartNew(
            RunConsumerLoop,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private void WakeOnCancel()
    {
        lock (_sync)
        {
            _throttledWaitForDrain = false;
            Monitor.PulseAll(_sync);
        }
    }

    public long CapacityBytes => _capacityBytes;

    public long BufferedBytes
    {
        get
        {
            lock (_sync)
                return _bufferedBytes;
        }
    }

    public int BufferPercent
    {
        get
        {
            long buffered = BufferedBytes;
            if (buffered <= 0)
                return 0;
            return (int)Math.Clamp(Math.Round(buffered * 100.0 / _capacityBytes), 0, 100);
        }
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (offset < 0 || count < 0 || offset + count > buffer.Length)
            throw new ArgumentOutOfRangeException(nameof(count));

        Write(buffer.AsSpan(offset, count));
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(BufferedRipStream));

        if (buffer.IsEmpty)
            return;

        // Split oversized writes so a single write never exceeds total queue capacity unnecessarily.
        const int maxChunkBytes = 256 * 1024;
        int offset = 0;
        while (offset < buffer.Length)
        {
            int chunkLen = Math.Min(maxChunkBytes, buffer.Length - offset);
            EnqueueChunk(buffer.Slice(offset, chunkLen));
            offset += chunkLen;
        }
    }

    private void EnqueueChunk(ReadOnlySpan<byte> chunk)
    {
        byte[] rented = ArrayPool<byte>.Shared.Rent(chunk.Length);
        chunk.CopyTo(rented);
        bool ownershipTransferred = false;

        try
        {
            lock (_sync)
            {
                while (true)
                {
                    _ct.ThrowIfCancellationRequested();
                    _consumerFailure?.Throw();
                    if (_aborted || Volatile.Read(ref _disposed) != 0)
                        throw new ObjectDisposedException(nameof(BufferedRipStream));
                    if (_completed)
                        throw new InvalidOperationException("Cannot write after Complete() has been called.");

                    if (_bufferedBytes >= _capacityBytes)
                        _throttledWaitForDrain = true;

                    bool mustWait = _throttledWaitForDrain
                        ? _bufferedBytes > _resumeThresholdBytes
                        : false;

                    if (!mustWait)
                    {
                        _queue.Enqueue((rented, chunk.Length));
                        _bufferedBytes += chunk.Length;
                        ownershipTransferred = true;
                        Monitor.PulseAll(_sync);
                        return;
                    }

                    Monitor.Wait(_sync);
                }
            }
        }
        finally
        {
            if (!ownershipTransferred)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Marks the producer side complete, waits for the consumer to flush all queued bytes to the
    /// underlying stream, and rethrows any consumer write failure.
    /// </summary>
    public void Complete()
    {
        lock (_sync)
        {
            if (!_completed)
            {
                _completed = true;
                _throttledWaitForDrain = false;
                Monitor.PulseAll(_sync);
            }
        }

        _consumerTask.GetAwaiter().GetResult();

        lock (_sync)
            _consumerFailure?.Throw();

        _inner.Flush();
    }

    public override void Flush()
    {
        lock (_sync)
        {
            while (_bufferedBytes > 0 && !_aborted && _consumerFailure is null)
                Monitor.Wait(_sync);

            _consumerFailure?.Throw();
        }

        _inner.Flush();
    }

    private void RunConsumerLoop()
    {
        try
        {
            while (true)
            {
                byte[]? rented = null;
                int count = 0;

                lock (_sync)
                {
                    while (_queue.Count == 0)
                    {
                        if (_aborted || _completed)
                            return;

                        Monitor.Wait(_sync);
                    }

                    if (_aborted)
                        return;

                    (rented, count) = _queue.Dequeue();
                }

                try
                {
                    _inner.Write(rented, 0, count);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                    lock (_sync)
                    {
                        _bufferedBytes = Math.Max(0, _bufferedBytes - count);
                        if (_bufferedBytes <= _resumeThresholdBytes)
                            _throttledWaitForDrain = false;
                        Monitor.PulseAll(_sync);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                _consumerFailure = ExceptionDispatchInfo.Capture(ex);
                _throttledWaitForDrain = false;
                DrainLocked();
                Monitor.PulseAll(_sync);
            }
        }
    }

    private void DrainLocked()
    {
        while (_queue.Count > 0)
        {
            var (buf, _) = _queue.Dequeue();
            ArrayPool<byte>.Shared.Return(buf);
        }
        _bufferedBytes = 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && disposing)
        {
            lock (_sync)
            {
                _aborted = true;
                _throttledWaitForDrain = false;
                DrainLocked();
                Monitor.PulseAll(_sync);
            }

            try
            {
                _consumerTask.Wait(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // Best-effort shutdown when aborting/disposing.
            }

            _ctReg.Dispose();

            if (!_leaveOpen)
            {
                try { _inner.Dispose(); } catch { }
            }
        }

        base.Dispose(disposing);
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
