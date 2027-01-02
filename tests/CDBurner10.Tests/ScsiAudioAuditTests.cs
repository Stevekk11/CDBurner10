using System.Buffers.Binary;
using System.Text;
using CDBurner10.Core.Native;

namespace CDBurner10.Tests;

public sealed class ScsiAudioAuditTests : IDisposable
{
    private readonly string _tempDir;

    public ScsiAudioAuditTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"CDBurner10_ScsiAudit_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private string WriteWavFile(
        string name,
        string containerId = "RIFF",
        string formType = "WAVE",
        ushort audioFormat = 1,
        ushort channels = 2,
        uint sampleRate = 44100,
        ushort bitsPerSample = 16,
        int pcmBytes = 2352,
        bool includeFmt = true,
        bool includeData = true,
        bool includeJunkBeforeData = false,
        bool dataBeforeFmt = false)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

        bw.Write(Encoding.ASCII.GetBytes(containerId));
        bw.Write(0u); // placeholder RIFF size
        bw.Write(Encoding.ASCII.GetBytes(formType));

        void WriteFmt()
        {
            ushort blockAlign = (ushort)(channels * (bitsPerSample / 8));
            uint byteRate = sampleRate * blockAlign;
            bw.Write(Encoding.ASCII.GetBytes("fmt "));
            bw.Write(16u);
            bw.Write(audioFormat);
            bw.Write(channels);
            bw.Write(sampleRate);
            bw.Write(byteRate);
            bw.Write(blockAlign);
            bw.Write(bitsPerSample);
        }

        void WriteData()
        {
            bw.Write(Encoding.ASCII.GetBytes("data"));
            bw.Write((uint)pcmBytes);
            bw.Write(new byte[pcmBytes]);
        }

        if (includeJunkBeforeData)
        {
            bw.Write(Encoding.ASCII.GetBytes("JUNK"));
            bw.Write(5u); // odd size to test word-alignment padding
            bw.Write(new byte[6]);
        }

        if (dataBeforeFmt)
        {
            if (includeData) WriteData();
            if (includeFmt) WriteFmt();
        }
        else
        {
            if (includeFmt) WriteFmt();
            if (includeData) WriteData();
        }

        byte[] bytes = ms.ToArray();
        if (bytes.Length >= 8)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), (uint)(bytes.Length - 8));

        string path = Path.Combine(_tempDir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public void IsRedBookPcmWav_AcceptsValid44100Stereo16BitPcm()
    {
        string path = WriteWavFile("valid.wav");

        bool ok = ScsiOpticalDevice.IsRedBookPcmWav(path, out string? reason);

        Assert.True(ok, reason);
        Assert.Null(reason);

        var (offset, length) = ScsiOpticalDevice.ReadWavPcmBounds(path);
        Assert.Equal(44, offset);
        Assert.Equal(2352, length);
    }

    [Fact]
    public void IsRedBookPcmWav_HandlesExtraOddPaddedChunkAndDataBeforeFmt()
    {
        string junkPath = WriteWavFile("junk.wav", includeJunkBeforeData: true, pcmBytes: 4704);
        Assert.True(ScsiOpticalDevice.IsRedBookPcmWav(junkPath, out string? junkReason), junkReason);
        var (junkOff, junkLen) = ScsiOpticalDevice.ReadWavPcmBounds(junkPath);
        Assert.Equal(44 + 8 + 6, junkOff);
        Assert.Equal(4704, junkLen);

        string reorderedPath = WriteWavFile("reordered.wav", dataBeforeFmt: true, pcmBytes: 2352);
        Assert.True(ScsiOpticalDevice.IsRedBookPcmWav(reorderedPath, out string? reorderedReason), reorderedReason);
        var (reorderedOff, reorderedLen) = ScsiOpticalDevice.ReadWavPcmBounds(reorderedPath);
        Assert.Equal(12 + 8, reorderedOff);
        Assert.Equal(2352, reorderedLen);
    }

    [Fact]
    public void IsRedBookPcmWav_RejectsInvalidFormatsAndFiles()
    {
        string missingFile = Path.Combine(_tempDir, "does_not_exist.wav");
        Assert.False(ScsiOpticalDevice.IsRedBookPcmWav(missingFile, out string? rMissing));
        Assert.False(string.IsNullOrWhiteSpace(rMissing));

        string truncated = Path.Combine(_tempDir, "short.wav");
        File.WriteAllBytes(truncated, new byte[10]);
        Assert.False(ScsiOpticalDevice.IsRedBookPcmWav(truncated, out string? rShort));
        Assert.Contains("short", rShort, StringComparison.OrdinalIgnoreCase);

        string rf64 = WriteWavFile("rf64.wav", containerId: "RF64");
        Assert.False(ScsiOpticalDevice.IsRedBookPcmWav(rf64, out string? rRf64));
        Assert.Contains("RF64", rRf64, StringComparison.OrdinalIgnoreCase);

        string badRate = WriteWavFile("48k.wav", sampleRate: 48000);
        Assert.False(ScsiOpticalDevice.IsRedBookPcmWav(badRate, out string? rRate));
        Assert.Contains("48000", rRate);

        string badDepth = WriteWavFile("24bit.wav", bitsPerSample: 24);
        Assert.False(ScsiOpticalDevice.IsRedBookPcmWav(badDepth, out string? rDepth));
        Assert.Contains("24", rDepth);

        string mono = WriteWavFile("mono.wav", channels: 1);
        Assert.False(ScsiOpticalDevice.IsRedBookPcmWav(mono, out string? rMono));
        Assert.Contains("channel", rMono, StringComparison.OrdinalIgnoreCase);

        string ieeeFloat = WriteWavFile("float.wav", audioFormat: 3, bitsPerSample: 32);
        Assert.False(ScsiOpticalDevice.IsRedBookPcmWav(ieeeFloat, out string? rFloat));
        Assert.Contains("format 3", rFloat, StringComparison.OrdinalIgnoreCase);

        string noData = WriteWavFile("nodata.wav", includeData: false);
        Assert.False(ScsiOpticalDevice.IsRedBookPcmWav(noData, out string? rNoData));
        Assert.Contains("data", rNoData, StringComparison.OrdinalIgnoreCase);

        string noFmt = WriteWavFile("nofmt.wav", includeFmt: false);
        Assert.False(ScsiOpticalDevice.IsRedBookPcmWav(noFmt, out string? rNoFmt));
        Assert.Contains("fmt", rNoFmt, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReadWavPcmBounds_ThrowsInvalidDataExceptionForNonRedBookWavs()
    {
        string[] invalidPaths =
        [
            WriteWavFile("bad_48k.wav", sampleRate: 48000),
            WriteWavFile("bad_24b.wav", bitsPerSample: 24),
            WriteWavFile("bad_mono.wav", channels: 1),
            WriteWavFile("bad_float.wav", audioFormat: 3, bitsPerSample: 32),
            WriteWavFile("bad_nodata.wav", includeData: false),
            WriteWavFile("bad_rf64.wav", containerId: "RF64"),
            Path.Combine(_tempDir, "bad_missing.wav")
        ];

        foreach (string path in invalidPaths)
        {
            Assert.Throws<InvalidDataException>(() => ScsiOpticalDevice.ReadWavPcmBounds(path));
        }
    }

    [Theory]
    [InlineData(0x00, 0xFF, 0xFF, 0xFF)] // FF:FF:FF sentinel
    [InlineData(0x00, 0x00, 0x00, 0x00)] // 00:00:00 empty
    [InlineData(0x01, 97, 26, 66)]       // Non-zero discInfo[16]
    [InlineData(0x00, 97, 60, 0)]        // Invalid sec >= 60
    [InlineData(0x00, 97, 26, 75)]       // Invalid frame >= 75
    [InlineData(0x00, 79, 59, 74)]       // Below 80:00:00 ATIP range
    [InlineData(0x00, 100, 0, 0)]        // At/above 100:00:00 ATIP range
    public void ParseLeadInFromDiscInfo_RejectsInvalidValues(byte b16, byte min, byte sec, byte frame)
    {
        var discInfo = new byte[34];
        discInfo[16] = b16;
        discInfo[17] = min;
        discInfo[18] = sec;
        discInfo[19] = frame;

        var (rMin, rSec, rFrame, len) = ScsiOpticalDevice.ParseLeadInFromDiscInfo(discInfo);
        Assert.Equal((byte)0, rMin);
        Assert.Equal((byte)0, rSec);
        Assert.Equal((byte)0, rFrame);
        Assert.Equal(4500, len);
    }

    [Fact]
    public void ParseLeadInFromDiscInfo_AcceptsValidMsfAndRejectsShortBuffer()
    {
        var valid = new byte[34];
        valid[16] = 0;
        valid[17] = 97;
        valid[18] = 26;
        valid[19] = 66;

        var (min, sec, frame, len) = ScsiOpticalDevice.ParseLeadInFromDiscInfo(valid);
        Assert.Equal((byte)97, min);
        Assert.Equal((byte)26, sec);
        Assert.Equal((byte)66, frame);
        Assert.Equal(450000 - ((97 * 60 + 26) * 75 + 66), len);

        var (sMin, sSec, sFrame, sLen) = ScsiOpticalDevice.ParseLeadInFromDiscInfo(new byte[19]);
        Assert.Equal((byte)0, sMin);
        Assert.Equal((byte)0, sSec);
        Assert.Equal((byte)0, sFrame);
        Assert.Equal(4500, sLen);
    }

    [Fact]
    public void DaoPreWriteRejectedException_InheritsFromIOExceptionAndPreservesDetails()
    {
        var inner = new InvalidOperationException("inner");
        var ex1 = new DaoPreWriteRejectedException("rejected", inner);
        Assert.IsAssignableFrom<IOException>(ex1);
        Assert.Equal("rejected", ex1.Message);
        Assert.Same(inner, ex1.InnerException);

        var ex2 = new DaoPreWriteRejectedException("cue rejected", 0x05, 0x24, 0x00);
        Assert.IsAssignableFrom<IOException>(ex2);
        Assert.Equal((byte)0x05, ex2.SenseKey);
        Assert.Equal((byte)0x24, ex2.Asc);
        Assert.Equal((byte)0x00, ex2.Ascq);
    }

    [Theory]
    [InlineData(0x70)]
    [InlineData(0x71)]
    public void ParseSenseKeyAscAscq_ParsesFixedFormat(byte responseCode)
    {
        var buf = new byte[18];
        buf[0] = responseCode;
        buf[2] = 0xE2; // ILI/EOM bits set; SK = 0x02
        buf[12] = 0x04;
        buf[13] = 0x08;

        var (sk, asc, ascq) = ScsiOpticalDevice.ParseSenseKeyAscAscq(buf);
        Assert.Equal((byte)0x02, sk);
        Assert.Equal((byte)0x04, asc);
        Assert.Equal((byte)0x08, ascq);
    }

    [Theory]
    [InlineData(0x72)]
    [InlineData(0x73)]
    public void ParseSenseKeyAscAscq_ParsesDescriptorFormat(byte responseCode)
    {
        var buf = new byte[18];
        buf[0] = responseCode;
        buf[1] = 0x03; // SK = 0x03
        buf[2] = 0x0C; // ASC = Write Error
        buf[3] = 0x00; // ASCQ = 0x00
        // Put decoy values at fixed-format offsets to prove descriptor path is used
        buf[12] = 0xAA;
        buf[13] = 0xBB;

        var (sk, asc, ascq) = ScsiOpticalDevice.ParseSenseKeyAscAscq(buf);
        Assert.Equal((byte)0x03, sk);
        Assert.Equal((byte)0x0C, asc);
        Assert.Equal((byte)0x00, ascq);
    }

    [Fact]
    public void ParseSenseKeyAscAscq_ReturnsZeroForEmptyUnknownOrShortBuffers()
    {
        Assert.Equal(((byte)0, (byte)0, (byte)0), ScsiOpticalDevice.ParseSenseKeyAscAscq(ReadOnlySpan<byte>.Empty));
        Assert.Equal(((byte)0, (byte)0, (byte)0), ScsiOpticalDevice.ParseSenseKeyAscAscq(new byte[3]));
        Assert.Equal(((byte)0, (byte)0, (byte)0), ScsiOpticalDevice.ParseSenseKeyAscAscq(new byte[18]));

        var fixedShort = new byte[10];
        fixedShort[0] = 0x70;
        fixedShort[2] = 0x05;
        Assert.Equal(((byte)0, (byte)0, (byte)0), ScsiOpticalDevice.ParseSenseKeyAscAscq(fixedShort));
    }

    [Fact]
    public void FormatScsiFailure_SurfacesWin32ErrorSenseAndScsiStatus()
    {
        Assert.Contains("Win32 error 5", ScsiOpticalDevice.FormatScsiFailure(0, 0, 0, 0, 5));
        Assert.Equal("Sense 03/0C/00", ScsiOpticalDevice.FormatScsiFailure(0x03, 0x0C, 0x00, 0x02, 0));
        Assert.Contains("0x08", ScsiOpticalDevice.FormatScsiFailure(0, 0, 0, 0x08, 0));
        Assert.Equal("Sense 00/00/00", ScsiOpticalDevice.FormatScsiFailure(0, 0, 0, 0, 0));
    }

    [Theory]
    [InlineData(0x00, 0x00, 0x00, 0x08, true)]  // BUSY
    [InlineData(0x00, 0x00, 0x00, 0x28, true)]  // TASK SET FULL
    [InlineData(0x02, 0x04, 0x01, 0x02, true)]  // Becoming ready
    [InlineData(0x02, 0x04, 0x04, 0x02, true)]  // Format in progress
    [InlineData(0x02, 0x04, 0x07, 0x02, true)]  // Operation in progress (OPC)
    [InlineData(0x02, 0x04, 0x08, 0x02, true)]  // Long write in progress
    [InlineData(0x03, 0x0C, 0x00, 0x02, false)] // Write error
    [InlineData(0x05, 0x2C, 0x00, 0x02, false)] // Command sequence error
    public void IsRetryableWriteError_ClassifiesCorrectly(byte sk, byte asc, byte ascq, byte scsiStatus, bool expected)
    {
        Assert.Equal(expected, ScsiOpticalDevice.IsRetryableWriteError(sk, asc, ascq, scsiStatus));
    }
}
