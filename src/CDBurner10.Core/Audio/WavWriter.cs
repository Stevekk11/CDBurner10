using System.Text;

namespace CDBurner10.Core.Audio;

internal sealed class WavWriter : IDisposable
{
    private readonly FileStream _stream;
    private readonly BinaryWriter _writer;
    private long _dataBytesWritten;
    private bool _closed;

    public string FileName { get; }

    public WavWriter(string fileName, int sampleRate = 44100, short channels = 2, short bitsPerSample = 16)
    {
        if (sampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "Sample rate must be positive.");
        if (channels <= 0)
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "Channel count must be positive.");
        if (bitsPerSample is not (8 or 16 or 24 or 32))
            throw new ArgumentOutOfRangeException(nameof(bitsPerSample), bitsPerSample, "Bits per sample must be 8, 16, 24, or 32.");

        long blockAlignLong = (long)channels * (bitsPerSample / 8);
        long byteRateLong = sampleRate * blockAlignLong;
        if (blockAlignLong > short.MaxValue || byteRateLong > uint.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(channels), "Audio format exceeds WAV header limits.");

        FileName = fileName;
        var dir = Path.GetDirectoryName(fileName);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        _stream = new FileStream(fileName, FileMode.Create, FileAccess.Write, FileShare.None);
        _writer = new BinaryWriter(_stream, Encoding.ASCII, leaveOpen: false);

        uint byteRate = (uint)byteRateLong;
        short blockAlign = (short)blockAlignLong;

        // 44-byte RIFF/WAVE PCM header (sizes patched on Close)
        _writer.Write("RIFF"u8);
        _writer.Write(0u); // ChunkSize placeholder
        _writer.Write("WAVE"u8);
        _writer.Write("fmt "u8);
        _writer.Write(16u); // Subchunk1Size (PCM)
        _writer.Write((short)1); // AudioFormat = PCM
        _writer.Write(channels);
        _writer.Write(sampleRate);
        _writer.Write(byteRate);
        _writer.Write(blockAlign);
        _writer.Write(bitsPerSample);
        _writer.Write("data"u8);
        _writer.Write(0u); // Subchunk2Size placeholder
    }

    public void WriteBytes(byte[] buffer, int offset, int count)
    {
        if (count <= 0) return;
        _stream.Write(buffer, offset, count);
        _dataBytesWritten += count;
    }

    public void WriteSamples(short[] samples, int byteCount)
    {
        if (byteCount <= 0) return;
        int sampleCount = Math.Min(samples.Length, byteCount / 2);
        var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(samples.AsSpan(0, sampleCount));
        _stream.Write(bytes);
        _dataBytesWritten += bytes.Length;
    }

    public void WriteSilence(int byteCount)
    {
        if (byteCount <= 0) return;
        // Align to 4-byte stereo 16-bit frame boundary
        byteCount = (byteCount / 4) * 4;
        var zeros = new byte[Math.Min(byteCount, 16384)];
        int remaining = byteCount;
        while (remaining > 0)
        {
            int chunk = Math.Min(remaining, zeros.Length);
            _stream.Write(zeros, 0, chunk);
            _dataBytesWritten += chunk;
            remaining -= chunk;
        }
    }

    public void Close()
    {
        if (_closed) return;
        try
        {
            if (_dataBytesWritten > uint.MaxValue - 36)
            {
                throw new InvalidOperationException(
                    $"WAV data size ({_dataBytesWritten} bytes) exceeds the 4 GiB RIFF limit.");
            }

            _writer.Flush();
            _stream.Seek(4, SeekOrigin.Begin);
            _writer.Write((uint)(36 + _dataBytesWritten));
            _stream.Seek(40, SeekOrigin.Begin);
            _writer.Write((uint)_dataBytesWritten);
            _writer.Flush();
        }
        finally
        {
            _closed = true;
            try { _writer.Dispose(); } catch { }
            try { _stream.Dispose(); } catch { }
        }
    }

    public void Dispose() => Close();
}
