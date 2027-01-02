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

    // =========================================================================
    // Wave 3 Audit Tests: H9, H10, H12, M2, M5, M6, M7, Verifier Note #2
    // =========================================================================

    [Fact]
    public void H12_BuildSaoCueSheet_ValidatesTrackCountAndSectorLimit()
    {
        Assert.Throws<InvalidOperationException>(() =>
            ScsiOpticalDevice.BuildSaoCueSheet([]));

        var hundredTracks = Enumerable.Repeat((300, 0), 100).ToList();
        Assert.Throws<InvalidOperationException>(() =>
            ScsiOpticalDevice.BuildSaoCueSheet(hundredTracks));

        // 150 pregap + 449,849 audio = 449,999 (99:59:74) -> valid
        byte[] maxValid = ScsiOpticalDevice.BuildSaoCueSheet([(449_849, 0)]);
        int leadOutOff = maxValid.Length - 8;
        Assert.Equal((byte)0xAA, maxValid[leadOutOff + 1]);
        Assert.Equal((byte)99, maxValid[leadOutOff + 5]);
        Assert.Equal((byte)59, maxValid[leadOutOff + 6]);
        Assert.Equal((byte)74, maxValid[leadOutOff + 7]);

        // 150 pregap + 449,850 audio = 450,000 (100:00:00) -> rejected
        Assert.Throws<InvalidOperationException>(() =>
            ScsiOpticalDevice.BuildSaoCueSheet([(449_850, 0)]));
    }

    [Fact]
    public void H12_ComputeTrackSectorsChecked_EnforcesMinMaxAndNonNegative()
    {
        Assert.Equal(300, ScsiOpticalDevice.ComputeTrackSectorsChecked(0));
        Assert.Equal(300, ScsiOpticalDevice.ComputeTrackSectorsChecked(2352));
        Assert.Equal(1000, ScsiOpticalDevice.ComputeTrackSectorsChecked(1000L * 2352));
        Assert.Throws<ArgumentOutOfRangeException>(() => ScsiOpticalDevice.ComputeTrackSectorsChecked(-1));
        Assert.Throws<InvalidOperationException>(() =>
            ScsiOpticalDevice.ComputeTrackSectorsChecked(450_000L * 2352));
    }

    [Fact]
    public void H10_And_H12_BurnEntryPoints_ValidateTrackCountAndMultiTrackTestBurn()
    {
        Assert.Throws<InvalidOperationException>(() =>
            ScsiOpticalDevice.BurnAudioDao("Z", [], "", "", false, false, 0, null, CancellationToken.None));

        var hundredDaoTracks = Enumerable.Range(1, 100)
            .Select(i => new ScsiOpticalDevice.DaoAudioTrack($"t{i}.wav", "", "", 0))
            .ToList();
        Assert.Throws<InvalidOperationException>(() =>
            ScsiOpticalDevice.BurnAudioDao("Z", hundredDaoTracks, "", "", false, false, 0, null, CancellationToken.None));

        Assert.Throws<InvalidOperationException>(() =>
            ScsiOpticalDevice.BurnAudioTao("Z", [], true, false, 0, null, CancellationToken.None));

        var hundredWavPaths = Enumerable.Range(1, 100).Select(i => $"t{i}.wav").ToList();
        Assert.Throws<InvalidOperationException>(() =>
            ScsiOpticalDevice.BurnAudioTao("Z", hundredWavPaths, true, false, 0, null, CancellationToken.None));

        Assert.Throws<NotSupportedException>(() =>
            ScsiOpticalDevice.BurnAudioTao("Z", ["a.wav", "b.wav"], true, testBurn: true, 0, null, CancellationToken.None));
    }

    [Fact]
    public void H10_TryParseTrackInfoNwa_RejectsInvalidNwaInFallback()
    {
        var tiBuf = new byte[36];
        tiBuf[2] = 3; // Track 3
        tiBuf[6] = 0x00; // Not blank
        tiBuf[7] = 0x00; // NWA invalid
        BinaryPrimitives.WriteUInt32BigEndian(tiBuf.AsSpan(8, 4), 12345); // startLba of closed track
        BinaryPrimitives.WriteUInt32BigEndian(tiBuf.AsSpan(12, 4), 99999);

        // Fallback 2 (allowBlankStartLbaFallback: false) must NOT return startLba of closed track
        Assert.False(ScsiOpticalDevice.TryParseTrackInfoNwa(tiBuf, 3, allowBlankStartLbaFallback: false, out _, out _));

        // Even with allowBlankStartLbaFallback: true, non-blank track with invalid NWA must fail
        Assert.False(ScsiOpticalDevice.TryParseTrackInfoNwa(tiBuf, 3, allowBlankStartLbaFallback: true, out _, out _));

        // Blank track with invalid NWA succeeds only when fallback is allowed
        tiBuf[6] = 0x40; // Blank
        Assert.True(ScsiOpticalDevice.TryParseTrackInfoNwa(tiBuf, 3, allowBlankStartLbaFallback: true, out int trkBlank, out int nwaBlank));
        Assert.Equal(3, trkBlank);
        Assert.Equal(12345, nwaBlank);
        Assert.False(ScsiOpticalDevice.TryParseTrackInfoNwa(tiBuf, 3, allowBlankStartLbaFallback: false, out _, out _));

        // Valid NWA succeeds in both modes
        tiBuf[6] = 0x00;
        tiBuf[7] = 0x01; // NWA valid
        Assert.True(ScsiOpticalDevice.TryParseTrackInfoNwa(tiBuf, 3, allowBlankStartLbaFallback: false, out int trkValid, out int nwaValid));
        Assert.Equal(3, trkValid);
        Assert.Equal(99999, nwaValid);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-100, 0)]
    [InlineData(150, 172)]      // 1x: 150 * 2352 / 2048 = 172.265625
    [InlineData(1200, 1378)]    // 8x
    [InlineData(7200, 8269)]    // 48x: 7200 * 2352 / 2048 = 8268.75
    [InlineData(100_000, 65535)] // Clamped to ushort.MaxValue
    public void M2_ScaleMode1SpeedToCdDaKBps_ScalesAndClamps(int mode1Speed, int expectedCdDa)
    {
        Assert.Equal(expectedCdDa, ScsiOpticalDevice.ScaleMode1SpeedToCdDaKBps(mode1Speed));
    }

    [Fact]
    public void M6_BuildSaoCueSheet_RespectsTrack1PreGapAbove150AndEnforcesMin150()
    {
        byte[] customGapCue = ScsiOpticalDevice.BuildSaoCueSheet([(1000, 300), (500, 75)]);
        // T1 I0 at 00:00:00
        Assert.Equal((byte)0x01, customGapCue[1 * 8 + 1]);
        Assert.Equal((byte)0x00, customGapCue[1 * 8 + 2]);
        Assert.Equal(0, customGapCue[1 * 8 + 5]);
        Assert.Equal(0, customGapCue[1 * 8 + 6]);
        Assert.Equal(0, customGapCue[1 * 8 + 7]);

        // T1 I1 at 300 frames = 00:04:00
        Assert.Equal((byte)0x01, customGapCue[2 * 8 + 1]);
        Assert.Equal((byte)0x01, customGapCue[2 * 8 + 2]);
        Assert.Equal(0, customGapCue[2 * 8 + 5]);
        Assert.Equal(4, customGapCue[2 * 8 + 6]);
        Assert.Equal(0, customGapCue[2 * 8 + 7]);

        // T2 I0 at 300 + 1000 = 1300 frames = 00:17:25
        Assert.Equal((byte)0x02, customGapCue[3 * 8 + 1]);
        Assert.Equal((byte)0x00, customGapCue[3 * 8 + 2]);
        Assert.Equal(0, customGapCue[3 * 8 + 5]);
        Assert.Equal(17, customGapCue[3 * 8 + 6]);
        Assert.Equal(25, customGapCue[3 * 8 + 7]);

        // Lead-out at 1300 + 75 + 500 = 1875 frames = 00:25:00
        Assert.Equal((byte)0xAA, customGapCue[5 * 8 + 1]);
        Assert.Equal(0, customGapCue[5 * 8 + 5]);
        Assert.Equal(25, customGapCue[5 * 8 + 6]);
        Assert.Equal(0, customGapCue[5 * 8 + 7]);

        // Track 1 pre-gap below 150 clamps up to 150 (00:02:00)
        byte[] minGapCue = ScsiOpticalDevice.BuildSaoCueSheet([(1000, 50)]);
        Assert.Equal(0, minGapCue[2 * 8 + 5]);
        Assert.Equal(2, minGapCue[2 * 8 + 6]);
        Assert.Equal(0, minGapCue[2 * 8 + 7]);
    }

    [Fact]
    public void M7_BuildCdTextPacks_99Tracks_StaysWithin253Packs_PreservesArtists_AndNulTerminates()
    {
        var tracks = Enumerable.Range(1, 99)
            .Select(i => new ScsiOpticalDevice.DaoAudioTrack(
                $"t{i}.wav",
                $"Track Title Number {i:D2} - Long Name!",
                $"Artist Name Number {i:D2} - Long Name!",
                0))
            .ToList();

        byte[] packs = ScsiOpticalDevice.BuildCdTextPacks("Huge 99 Track Compilation Album", "Various Artists Compilation", tracks);

        Assert.NotEmpty(packs);
        Assert.Equal(0, packs.Length % 18);
        int totalPacks = packs.Length / 18;
        Assert.True(totalPacks <= 256, $"Total packs {totalPacks} exceeded 256");

        var titleBytes = new List<byte>();
        var artistBytes = new List<byte>();
        int titlePacks = 0;
        int artistPacks = 0;
        int sizeInfoPacks = 0;

        for (int i = 0; i < totalPacks; i++)
        {
            var p = packs.AsSpan(i * 18, 18);
            Assert.Equal((byte)i, p[2]); // Monotonic sequence number 0..255
            switch (p[0])
            {
                case 0x80:
                    titlePacks++;
                    titleBytes.AddRange(p.Slice(4, 12).ToArray());
                    break;
                case 0x81:
                    artistPacks++;
                    artistBytes.AddRange(p.Slice(4, 12).ToArray());
                    break;
                case 0x8F:
                    sizeInfoPacks++;
                    break;
            }
        }

        Assert.Equal(3, sizeInfoPacks);
        Assert.True(titlePacks + artistPacks <= 253, $"Text packs {titlePacks + artistPacks} exceeded 253");
        Assert.True(titlePacks > 0, "Expected 0x80 title packs");
        Assert.True(artistPacks > 0, "Expected 0x81 artist packs (must not be starved by titles)");
        Assert.Equal((byte)0x00, titleBytes[^1]);
        Assert.Equal((byte)0x00, artistBytes[^1]);

        // Verify the final non-zero string in each block is intact (not truncated mid-string)
        string[] parsedTitles = Encoding.Latin1.GetString(titleBytes.ToArray()).TrimEnd('\0').Split('\0');
        Assert.Equal("Huge 99 Track Compilation Album", parsedTitles[0]);
        for (int t = 1; t < parsedTitles.Length; t++)
            Assert.Equal(tracks[t - 1].Title, parsedTitles[t]);

        string[] parsedArtists = Encoding.Latin1.GetString(artistBytes.ToArray()).TrimEnd('\0').Split('\0');
        Assert.Equal("Various Artists Compilation", parsedArtists[0]);
        for (int t = 1; t < parsedArtists.Length; t++)
            Assert.Equal(tracks[t - 1].Artist, parsedArtists[t]);
    }

    [Fact]
    public void M7_BuildCdTextPacks_ShortArtistsWithLongTitles_PreservesAllArtistsAndMaximizesTitles()
    {
        var tracks = Enumerable.Range(1, 99)
            .Select(i => new ScsiOpticalDevice.DaoAudioTrack(
                $"t{i}.wav",
                $"Very Long Track Title Number {i:D2} For Testing Budget Split!",
                "",
                0))
            .ToList();

        byte[] packs = ScsiOpticalDevice.BuildCdTextPacks("Album Title", "Sole Artist", tracks);
        int totalPacks = packs.Length / 18;
        Assert.True(totalPacks <= 256);

        var titleBytes = new List<byte>();
        var artistBytes = new List<byte>();
        for (int i = 0; i < totalPacks; i++)
        {
            var p = packs.AsSpan(i * 18, 18);
            if (p[0] == 0x80) titleBytes.AddRange(p.Slice(4, 12).ToArray());
            else if (p[0] == 0x81) artistBytes.AddRange(p.Slice(4, 12).ToArray());
        }

        Assert.Equal((byte)0x00, titleBytes[^1]);
        Assert.Equal((byte)0x00, artistBytes[^1]);

        string[] parsedArtists = Encoding.Latin1.GetString(artistBytes.ToArray()).TrimEnd('\0').Split('\0');
        Assert.Equal("Sole Artist", parsedArtists[0]);
        int artistPackCount = artistBytes.Count / 12;
        int titlePackCount = titleBytes.Count / 12;
        Assert.True(titlePackCount + artistPackCount <= 253);
        Assert.True(titlePackCount > 200, $"Expected titles to use remaining budget, got {titlePackCount}");
    }

    [Fact]
    public void M7_BuildCdTextPacks_SingleOverlongTitle_TruncatesCleanlyWithNul()
    {
        var tracks = new List<ScsiOpticalDevice.DaoAudioTrack>
        {
            new("t1.wav", new string('A', 4000), "", 0)
        };

        byte[] packs = ScsiOpticalDevice.BuildCdTextPacks("", "", tracks);
        int totalPacks = packs.Length / 18;
        Assert.Equal(256, totalPacks); // 253 title packs + 3x 0x8F

        var titleBytes = new List<byte>();
        for (int i = 0; i < totalPacks; i++)
        {
            var p = packs.AsSpan(i * 18, 18);
            if (p[0] == 0x80) titleBytes.AddRange(p.Slice(4, 12).ToArray());
        }

        Assert.Equal(253 * 12, titleBytes.Count);
        Assert.Equal((byte)0x00, titleBytes[^1]);
    }

    [Fact]
    public void H9_BuildAudioWriteParametersModeSelectBuffer_ValidatesBoundsAndSetsFields()
    {
        // Short buffer / wrong page / truncated pageLen / oversized blockDescLen
        Assert.Null(ScsiOpticalDevice.BuildAudioWriteParametersModeSelectBuffer(new byte[8], true, true, false, true, out _));

        var wrongPage = new byte[60];
        BinaryPrimitives.WriteUInt16BigEndian(wrongPage.AsSpan(0, 2), 58);
        wrongPage[8] = 0x2A;
        wrongPage[9] = 0x32;
        Assert.Null(ScsiOpticalDevice.BuildAudioWriteParametersModeSelectBuffer(wrongPage, true, true, false, true, out _));

        var truncatedPage = new byte[20];
        BinaryPrimitives.WriteUInt16BigEndian(truncatedPage.AsSpan(0, 2), 18);
        truncatedPage[8] = 0x05;
        truncatedPage[9] = 0x32; // Claims 52 bytes total page, exceeds buffer
        Assert.Null(ScsiOpticalDevice.BuildAudioWriteParametersModeSelectBuffer(truncatedPage, true, true, false, true, out _));

        var badBlockDesc = new byte[60];
        BinaryPrimitives.WriteUInt16BigEndian(badBlockDesc.AsSpan(0, 2), 58);
        BinaryPrimitives.WriteUInt16BigEndian(badBlockDesc.AsSpan(6, 2), 56);
        Assert.Null(ScsiOpticalDevice.BuildAudioWriteParametersModeSelectBuffer(badBlockDesc, true, true, false, true, out _));

        // Valid Mode Page 0x05 (mirrors HL-DT-ST DVDRAM GH24NSD1 probe #15)
        var sense = new byte[60];
        BinaryPrimitives.WriteUInt16BigEndian(sense.AsSpan(0, 2), 58);
        sense[8] = 0x85; // PS=1, PageCode=0x05
        sense[9] = 0x32; // 50-byte payload
        sense[8 + 5] = 0x07; // Stale non-zero LinkSize
        sense[8 + 14] = 0x01;
        sense[8 + 15] = 0x2C; // Stale 300-frame pause

        // SAO with TestWrite + BUFE=1
        byte[]? sao = ScsiOpticalDevice.BuildAudioWriteParametersModeSelectBuffer(sense, isSao: true, finalizeDisc: true, testBurn: true, bufe: true, out string? saoErr);
        Assert.NotNull(sao);
        Assert.Null(saoErr);
        Assert.Equal((byte)0x05, sao[8]);        // PS bit cleared
        Assert.Equal((byte)0x52, sao[8 + 2]);    // BUFE(0x40) | TestWrite(0x10) | SAO(0x02)
        Assert.Equal((byte)0x00, sao[8 + 3]);    // Closed / 2-ch audio
        Assert.Equal((byte)0x00, sao[8 + 4]);    // Raw 2352B
        Assert.Equal((byte)0x00, sao[8 + 5]);    // LinkSize cleared
        Assert.Equal((byte)0x00, sao[8 + 8]);    // CD-DA
        Assert.Equal(0, BinaryPrimitives.ReadUInt16BigEndian(sao.AsSpan(8 + 14, 2))); // Audio Pause Length = 0

        // TAO open (finalizeDisc=false), BUFE=0
        byte[]? tao = ScsiOpticalDevice.BuildAudioWriteParametersModeSelectBuffer(sense, isSao: false, finalizeDisc: false, testBurn: false, bufe: false, out string? taoErr);
        Assert.NotNull(tao);
        Assert.Null(taoErr);
        Assert.Equal((byte)0x01, tao[8 + 2]);    // TAO(0x01), BUFE=0, TestWrite=0
        Assert.Equal((byte)0xC0, tao[8 + 3]);    // MultiSession=next session allowed
        Assert.Equal((byte)0x00, tao[8 + 5]);    // LinkSize cleared
        Assert.Equal(150, BinaryPrimitives.ReadUInt16BigEndian(tao.AsSpan(8 + 14, 2))); // Audio Pause Length = 150
    }

    [Theory]
    [InlineData(false, 0x05, 0, true)]  // Drive explicitly rejected lead-in before any write
    [InlineData(true, 0x05, 0, false)]  // Already wrote a lead-in batch
    [InlineData(false, 0x03, 0, false)] // Medium error -> do not retry fallback cue
    [InlineData(false, 0x04, 0, false)] // Hardware error -> do not retry fallback cue
    [InlineData(false, 0x02, 0, false)] // Timeout / not-ready exhaustion
    [InlineData(false, 0x05, 5, false)] // Win32 error present
    public void VerifierNote2_ShouldRetryLeadInWithStandardCue_OnlyOnPreWriteIllegalRequest(
        bool wroteAnyLeadInBatch, byte senseKey, int win32Error, bool expected)
    {
        Assert.Equal(expected, ScsiOpticalDevice.ShouldRetryLeadInWithStandardCue(wroteAnyLeadInBatch, senseKey, win32Error));
    }

    [Fact]
    public void M5_ManagedComStream_CopyTo_HandlesNegativeCbUlongMax()
    {
        byte[] payload = Enumerable.Range(0, 70_000).Select(i => (byte)(i & 0xFF)).ToArray();
        using var src = new MemoryStream(payload);
        using var dst = new MemoryStream();
        using var srcCom = new ManagedComStream(src, leaveOpen: true);
        using var dstCom = new ManagedComStream(dst, leaveOpen: true);

        IntPtr readPtr = System.Runtime.InteropServices.Marshal.AllocHGlobal(sizeof(long));
        IntPtr writtenPtr = System.Runtime.InteropServices.Marshal.AllocHGlobal(sizeof(long));
        try
        {
            srcCom.CopyTo(dstCom, -1L, readPtr, writtenPtr);
            Assert.Equal(payload.LongLength, System.Runtime.InteropServices.Marshal.ReadInt64(readPtr));
            Assert.Equal(payload.LongLength, System.Runtime.InteropServices.Marshal.ReadInt64(writtenPtr));
            Assert.Equal(payload, dst.ToArray());
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(readPtr);
            System.Runtime.InteropServices.Marshal.FreeHGlobal(writtenPtr);
        }
    }
}
