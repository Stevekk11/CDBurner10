using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using STATSTG = System.Runtime.InteropServices.ComTypes.STATSTG;

namespace CDBurner10.Core.Iso;

/// <summary>
/// Thread-safe, zero-copy read-only Stream over one or more byte extents inside a shared backing Stream.
/// Allows thousands of ISO entries to share a single open OS file handle during browsing, extraction, and rebuild.
/// </summary>
public sealed class SharedExtentReadStream : Stream
{
    private readonly Stream _backingStream;
    private readonly object _syncLock;
    private readonly IsoFileExtent[] _extents;
    private readonly long _totalLength;
    private long _position;
    private bool _disposed;

    public SharedExtentReadStream(Stream backingStream, object syncLock, IReadOnlyList<IsoFileExtent> extents)
    {
        _backingStream = backingStream ?? throw new ArgumentNullException(nameof(backingStream));
        _syncLock = syncLock ?? throw new ArgumentNullException(nameof(syncLock));
        if (extents is null) throw new ArgumentNullException(nameof(extents));

        _extents = extents.ToArray();
        long total = 0;
        foreach (var ext in _extents)
        {
            if (ext.Offset < 0 || ext.Length < 0)
                throw new ArgumentOutOfRangeException(nameof(extents), "Extent offset and length must be non-negative.");
            total += ext.Length;
        }
        _totalLength = total;
    }

    public SharedExtentReadStream(Stream backingStream, object syncLock, long offset, long length)
        : this(backingStream, syncLock, [new IsoFileExtent(offset, length)])
    {
    }

    public override bool CanRead => !_disposed;
    public override bool CanSeek => !_disposed;
    public override bool CanWrite => false;
    public override long Length => _totalLength;

    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (offset + count > buffer.Length) throw new ArgumentException("Offset and count exceed buffer length.");

        if (count == 0 || _position >= _totalLength)
            return 0;

        int totalRead = 0;
        long remaining = Math.Min(count, _totalLength - _position);

        lock (_syncLock)
        {
            long extentStart = 0;
            for (int i = 0; i < _extents.Length && remaining > 0; i++)
            {
                var ext = _extents[i];
                long extentEnd = extentStart + ext.Length;
                if (_position >= extentEnd)
                {
                    extentStart = extentEnd;
                    continue;
                }

                long inExtentPos = _position - extentStart;
                long available = ext.Length - inExtentPos;
                int toRead = (int)Math.Min(remaining, available);

                long filePos = ext.Offset + inExtentPos;
                if (filePos >= _backingStream.Length)
                    break;

                _backingStream.Seek(filePos, SeekOrigin.Begin);
                int read = _backingStream.Read(buffer, offset + totalRead, toRead);
                if (read <= 0)
                    break;

                totalRead += read;
                _position += read;
                remaining -= read;
                extentStart = extentEnd;
            }
        }

        return totalRead;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _totalLength + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };

        if (target < 0)
            throw new IOException("Cannot seek before the beginning of the stream.");

        _position = target;
        return _position;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        _disposed = true;
        base.Dispose(disposing);
    }
}

/// <summary>
/// Thread-safe read-only wrapper around a Stream returned by DiscUtils.Udf.UdfReader
/// so multiple concurrent or sequential callers maintain independent positions.
/// </summary>
internal sealed class SynchronizedReadStream : Stream
{
    private readonly Stream _inner;
    private readonly object _syncLock;
    private readonly bool _ownsInner;
    private readonly long _length;
    private long _position;
    private bool _disposed;

    public SynchronizedReadStream(Stream inner, object syncLock, long length, bool ownsInner = true)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _syncLock = syncLock ?? throw new ArgumentNullException(nameof(syncLock));
        _length = Math.Max(0, length);
        _ownsInner = ownsInner;
    }

    public override bool CanRead => !_disposed;
    public override bool CanSeek => !_disposed;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (count == 0 || _position >= _length) return 0;

        lock (_syncLock)
        {
            _inner.Seek(_position, SeekOrigin.Begin);
            int toRead = (int)Math.Min(count, _length - _position);
            int read = _inner.Read(buffer, offset, toRead);
            _position += read;
            return read;
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        if (target < 0)
            throw new IOException("Cannot seek before the beginning of the stream.");
        _position = target;
        return _position;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            if (disposing && _ownsInner)
            {
                lock (_syncLock)
                {
                    _inner.Dispose();
                }
            }
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// Minimal COM IStream adapter over a read-only seekable managed Stream for zero-copy IMAPI2FS rebuilds.
/// </summary>
public sealed class ManagedReadOnlyIStream : IStream, IDisposable
{
    private const int STGTY_STREAM = 2;
    private const int STGM_READ = 0;

    private readonly Stream _stream;
    private readonly string _name;
    private readonly bool _ownsStream;
    private bool _disposed;

    public ManagedReadOnlyIStream(Stream stream, string name = "stream", bool ownsStream = true)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        if (!stream.CanRead || !stream.CanSeek)
            throw new ArgumentException("Stream must be readable and seekable.", nameof(stream));
        _name = name;
        _ownsStream = ownsStream;
    }

    public void Read(byte[] pv, int cb, nint pcbRead)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int read = cb > 0 ? _stream.Read(pv, 0, cb) : 0;
        if (pcbRead != nint.Zero)
            Marshal.WriteInt32(pcbRead, read);
    }

    public void Write(byte[] pv, int cb, nint pcbWritten) =>
        throw new NotSupportedException("ManagedReadOnlyIStream is read-only.");

    public void Seek(long dlibMove, int dwOrigin, nint plibNewPosition)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var origin = dwOrigin switch
        {
            0 => SeekOrigin.Begin,
            1 => SeekOrigin.Current,
            2 => SeekOrigin.End,
            _ => throw new ArgumentOutOfRangeException(nameof(dwOrigin))
        };

        long newPos = _stream.Seek(dlibMove, origin);
        if (plibNewPosition != nint.Zero)
            Marshal.WriteInt64(plibNewPosition, newPos);
    }

    public void SetSize(long libNewSize) =>
        throw new NotSupportedException("ManagedReadOnlyIStream is read-only.");

    public void CopyTo(IStream pstm, long cb, nint pcbRead, nint pcbWritten)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(pstm);

        byte[] buffer = new byte[Math.Min(65536, cb > 0 ? cb : 65536)];
        long remaining = cb;
        long totalRead = 0;
        long totalWritten = 0;

        while (remaining > 0)
        {
            int toRead = (int)Math.Min(remaining, buffer.Length);
            int read = _stream.Read(buffer, 0, toRead);
            if (read <= 0) break;

            totalRead += read;
            nint writtenPtr = Marshal.AllocHGlobal(sizeof(int));
            try
            {
                pstm.Write(buffer, read, writtenPtr);
                totalWritten += Marshal.ReadInt32(writtenPtr);
            }
            finally
            {
                Marshal.FreeHGlobal(writtenPtr);
            }
            remaining -= read;
        }

        if (pcbRead != nint.Zero) Marshal.WriteInt64(pcbRead, totalRead);
        if (pcbWritten != nint.Zero) Marshal.WriteInt64(pcbWritten, totalWritten);
    }

    public void Commit(int grfCommitFlags) { }

    public void Revert() =>
        throw new NotSupportedException("ManagedReadOnlyIStream is read-only.");

    public void LockRegion(long libOffset, long cb, int dwLockType) { }

    public void UnlockRegion(long libOffset, long cb, int dwLockType) { }

    public void Stat(out STATSTG pstatstg, int grfStatFlag)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        pstatstg = new STATSTG
        {
            pwcsName = (grfStatFlag & 1) == 0 ? _name : null!,
            type = STGTY_STREAM,
            cbSize = _stream.Length,
            grfMode = STGM_READ
        };
    }

    public void Clone(out IStream ppstm) =>
        throw new NotSupportedException("Clone is not supported on ManagedReadOnlyIStream.");

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            if (_ownsStream)
                _stream.Dispose();
        }
    }
}
