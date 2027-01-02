using System.Buffers.Binary;
using System.Reflection;
using CDBurner10.Core.Audio;
using CDBurner10.Core.Settings;
using NAudio.Wave;

namespace CDBurner10.Tests;

public sealed class DecodePipelineAuditTests
{
    private sealed class ArraySampleProvider : ISampleProvider
    {
        private readonly float[] _data;
        private int _pos;

        public WaveFormat WaveFormat { get; }

        public ArraySampleProvider(float[] data, int sampleRate, int channels)
        {
            _data = data;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        }

        public int Read(Span<float> buffer)
        {
            int take = Math.Min(buffer.Length, _data.Length - _pos);
            if (take <= 0) return 0;
            _data.AsSpan(_pos, take).CopyTo(buffer);
            _pos += take;
            return take;
        }
    }

    private static float[] ReadAllStereo(ISampleProvider provider)
    {
        var all = new List<float>();
        var buf = new float[256];
        int read;
        while ((read = provider.Read(buf)) > 0)
        {
            all.AddRange(buf.AsSpan(0, read).ToArray());
        }
        return all.ToArray();
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(8)]
    public void DownmixToStereo_PreservesFrameCountAndPreventsClipping(int channels)
    {
        const int frames = 16;
        var input = new float[frames * channels];
        for (int f = 0; f < frames; f++)
        {
            float sign = f % 2 == 0 ? 1f : -1f;
            for (int c = 0; c < channels; c++)
                input[f * channels + c] = sign;
        }

        var stereo = CrossfadingAudioConverter.DownmixToStereo(new ArraySampleProvider(input, 44100, channels));
        Assert.Equal(2, stereo.WaveFormat.Channels);
        Assert.Equal(44100, stereo.WaveFormat.SampleRate);

        var output = ReadAllStereo(stereo);
        Assert.Equal(frames * 2, output.Length);
        Assert.All(output, sample => Assert.InRange(sample, -1f, 1f));
        Assert.All(output, sample => Assert.True(float.IsFinite(sample)));
    }

    [Fact]
    public void DownmixToStereo_MapsQuad51And71ChannelsProperly()
    {
        // Quad (4ch): FL, FR, BL, BR
        var quad = new float[]
        {
            1f, 0f, 0f, 0f, // FL -> L only
            0f, 1f, 0f, 0f, // FR -> R only
            0f, 0f, 1f, 0f, // BL -> L only
            0f, 0f, 0f, 1f  // BR -> R only
        };
        var quadOut = ReadAllStereo(CrossfadingAudioConverter.DownmixToStereo(new ArraySampleProvider(quad, 44100, 4)));
        Assert.Equal(8, quadOut.Length);
        Assert.True(quadOut[0] > 0.5f && quadOut[1] == 0f);
        Assert.True(quadOut[2] == 0f && quadOut[3] > 0.5f);
        Assert.True(quadOut[4] > 0.3f && quadOut[5] == 0f);
        Assert.True(quadOut[6] == 0f && quadOut[7] > 0.3f);

        // 5.1 (6ch): FL, FR, C, LFE, BL, BR
        var fiveOne = new float[]
        {
            0f, 0f, 1f, 0f, 0f, 0f, // C -> equal L & R
            0f, 0f, 0f, 1f, 0f, 0f, // LFE -> excluded (0, 0)
            0f, 0f, 0f, 0f, 1f, 0f, // BL -> L only
            0f, 0f, 0f, 0f, 0f, 1f  // BR -> R only
        };
        var fiveOneOut = ReadAllStereo(CrossfadingAudioConverter.DownmixToStereo(new ArraySampleProvider(fiveOne, 44100, 6)));
        Assert.Equal(8, fiveOneOut.Length);
        Assert.True(fiveOneOut[0] > 0.2f && Math.Abs(fiveOneOut[0] - fiveOneOut[1]) < 1e-5f);
        Assert.Equal(0f, fiveOneOut[2]);
        Assert.Equal(0f, fiveOneOut[3]);
        Assert.True(fiveOneOut[4] > 0.2f && fiveOneOut[5] == 0f);
        Assert.True(fiveOneOut[6] == 0f && fiveOneOut[7] > 0.2f);

        // 7.1 (8ch): FL, FR, C, LFE, BL, BR, SL, SR
        var sevenOne = new float[]
        {
            0f, 0f, 0f, 0f, 0f, 0f, 1f, 0f, // SL -> L only
            0f, 0f, 0f, 0f, 0f, 0f, 0f, 1f, // SR -> R only
            float.NaN, float.PositiveInfinity, float.NegativeInfinity, 0f, 0f, 0f, 0f, 0f // non-finite -> 0
        };
        var sevenOneOut = ReadAllStereo(CrossfadingAudioConverter.DownmixToStereo(new ArraySampleProvider(sevenOne, 44100, 8)));
        Assert.Equal(6, sevenOneOut.Length);
        Assert.True(sevenOneOut[0] > 0.2f && sevenOneOut[1] == 0f);
        Assert.True(sevenOneOut[2] == 0f && sevenOneOut[3] > 0.2f);
        Assert.Equal(0f, sevenOneOut[4]);
        Assert.Equal(0f, sevenOneOut[5]);
    }

    [Fact]
    public void CrossfadingAudioConverter_TempDirectory_IsolatesOutputOutsideTempRip()
    {
        using var tmp = new TempDirectory();
        var wav = tmp.CreateSyntheticWav("isolated.wav", 1000);
        var customTemp = Path.Combine(tmp.Path, "burn-session-temp");
        var defaultRipDir = Path.GetFullPath(SettingsService.Default.GetTempRipDirectory());

        using var conv = new CrossfadingAudioConverter
        {
            TargetSampleRate = 44100,
            TempDirectory = customTemp
        };

        var outPath = conv.ToWav(wav);
        Assert.True(Directory.Exists(customTemp));
        Assert.True(File.Exists(outPath));
        Assert.StartsWith(Path.GetFullPath(customTemp), Path.GetFullPath(outPath), StringComparison.OrdinalIgnoreCase);
        Assert.False(Path.GetFullPath(outPath).StartsWith(defaultRipDir, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void WriteSplitFiles_SkipsNonFinitePositions_AndRejectsAllNonFinite()
    {
        using var tmp = new TempDirectory();
        var wav = tmp.CreateSyntheticWav("split_audit.wav", 2000);
        var customTemp = Path.Combine(tmp.Path, "splits");

        using var conv = new CrossfadingAudioConverter
        {
            TargetSampleRate = 44100,
            TempDirectory = customTemp
        };

        // Mixed finite and non-finite positions: skips NaN/Infinity safely
        var parts = conv.ToWav(wav, [0.0, double.NaN, 1.0, double.PositiveInfinity, double.NegativeInfinity], 0f, 0f);
        Assert.Equal(2, parts.Length);
        Assert.All(parts, p => Assert.True(File.Exists(p)));
        var d0 = AudioTagReader.Read(parts[0]).Duration.TotalSeconds;
        var d1 = AudioTagReader.Read(parts[1]).Duration.TotalSeconds;
        Assert.InRange(d0, 0.9, 1.1);
        Assert.InRange(d1, 0.9, 1.1);

        // All non-finite positions: throws ArgumentException and leaves no temp WAVs
        var before = Directory.GetFiles(customTemp, "*.wav").ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Throws<ArgumentException>(() => conv.ToWav(wav, [double.NaN, double.PositiveInfinity], 0f, 0f));
        var after = Directory.GetFiles(customTemp, "*.wav");
        Assert.Equal(before.Count, after.Length);
    }

    [Fact]
    public void WriteSplitFiles_CleansUpCreatedTempFilesOnCancellation()
    {
        using var tmp = new TempDirectory();
        var wav = tmp.CreateSyntheticWav("split_cancel.wav", 2000);
        var customTemp = Path.Combine(tmp.Path, "cancel-splits");
        Directory.CreateDirectory(customTemp);

        using var cts = new CancellationTokenSource();
        var progress = new ImmediateCancelProgress(cts);

        using var conv = new CrossfadingAudioConverter
        {
            TargetSampleRate = 44100,
            TempDirectory = customTemp
        };

        Assert.ThrowsAny<OperationCanceledException>(() =>
            conv.ToWav(wav, [0.0, 0.5, 1.0, 1.5], 0f, 0f, progress, cts.Token));

        Assert.Empty(Directory.GetFiles(customTemp, "*.wav"));
    }

    private sealed class ImmediateCancelProgress(CancellationTokenSource cts) : IProgress<double>
    {
        public void Report(double value)
        {
            if (value >= 25.0)
                cts.Cancel();
        }
    }

    [Fact]
    public void BassAudioEngine_ExcludesDrmM4p()
    {
        var exts = BassAudioEngine.GetSupportedExtensions(includePlaylists: false);
        Assert.DoesNotContain(".m4p", exts);

        var extsWithPlaylists = BassAudioEngine.GetSupportedExtensions(includePlaylists: true);
        Assert.DoesNotContain(".m4p", extsWithPlaylists);

        var filters = BassAudioEngine.GetSupportedExtensions(includePlaylists: false, formatAsFilter: true);
        Assert.DoesNotContain("*.m4p", filters);

        Assert.False(BassAudioEngine.IsAudioFile(@"C:\Music\protected.m4p"));
    }

    [Fact]
    public void CreateUnsupportedWithoutFfmpegException_ProvidesActionableMessages()
    {
        var drmEx = CrossfadingAudioConverter.CreateUnsupportedWithoutFfmpegException(@"C:\Music\song.m4p");
        Assert.IsType<NotSupportedException>(drmEx);
        Assert.Contains("DRM", drmEx.Message, StringComparison.OrdinalIgnoreCase);

        var opusEx = CrossfadingAudioConverter.CreateUnsupportedWithoutFfmpegException(@"C:\Music\song.opus");
        Assert.Contains("ffmpeg", opusEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(".opus", opusEx.Message, StringComparison.OrdinalIgnoreCase);

        var mp4Ex = CrossfadingAudioConverter.CreateUnsupportedWithoutFfmpegException(@"C:\Videos\clip.mp4");
        Assert.Contains("ffmpeg", mp4Ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(".mp4", mp4Ex.Message, StringComparison.OrdinalIgnoreCase);

        using var tmp = new TempDirectory();
        var fakeM4p = Path.Combine(tmp.Path, "drm.m4p");
        File.WriteAllBytes(fakeM4p, [0, 1, 2, 3]);
        using var conv = new CrossfadingAudioConverter { TempDirectory = tmp.Path };
        var thrown = Assert.Throws<NotSupportedException>(() => conv.ToWav(fakeM4p));
        Assert.Contains("DRM", thrown.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(0, 2, 16)]
    [InlineData(-44100, 2, 16)]
    [InlineData(44100, 0, 16)]
    [InlineData(44100, -1, 16)]
    [InlineData(44100, 2, 12)]
    [InlineData(44100, 2, 64)]
    public void WavWriter_Ctor_ValidatesParameters(int sampleRate, short channels, short bitsPerSample)
    {
        using var tmp = new TempDirectory();
        var path = Path.Combine(tmp.Path, "bad.wav");
        Assert.Throws<ArgumentOutOfRangeException>(() => new WavWriter(path, sampleRate, channels, bitsPerSample));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void WavWriter_Close_GuardsRiffOverflow_AndAlwaysReleasesHandle()
    {
        using var tmp = new TempDirectory();
        var path = Path.Combine(tmp.Path, "overflow.wav");
        var writer = new WavWriter(path, 44100, 2, 16);

        var field = typeof(WavWriter).GetField("_dataBytesWritten", BindingFlags.Instance | BindingFlags.NonPublic)!;
        field.SetValue(writer, (long)uint.MaxValue - 35);

        Assert.Throws<InvalidOperationException>(writer.Close);

        // Handle must be released even though Close threw (no leaked FileShare.None lock).
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.True(fs.Length >= 44);
        }

        // Subsequent Dispose/Close must be a no-op.
        writer.Dispose();
    }

    [Fact]
    public void ComputeSafeInitialCapacity_ClampsToActualLengthCapsAt64MiB_AndRejectsAboveArrayMaxLength()
    {
        // Corrupt header claiming 3 GB inside a 1 KiB file -> clamped to actual file length
        Assert.Equal(1024, CrossfadingAudioConverter.ComputeSafeInitialCapacity(3_000_000_000L, 1024L));

        // Large legitimate file -> capped at 64 MiB initial pre-allocation
        Assert.Equal(
            CrossfadingAudioConverter.MaxInitialMemoryStreamCapacity,
            CrossfadingAudioConverter.ComputeSafeInitialCapacity(500_000_000L, 500_000_000L));

        // Both claimed and actual exceed Array.MaxLength -> throws clear InvalidOperationException
        Assert.Throws<InvalidOperationException>(() =>
            CrossfadingAudioConverter.ComputeSafeInitialCapacity((long)Array.MaxLength + 1, (long)Array.MaxLength + 1));
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("  +Infinity dB ")]
    public void AudioTagReader_ReplayGainParsing_RejectsNonFiniteValues(string raw)
    {
        Assert.Null(AudioTagReader.ParseReplayGainDb(raw));
        Assert.Null(AudioTagReader.ParseReplayGainPeak(raw));
    }

    [Fact]
    public void AudioTagReader_ReplayGainPeakParsing_RejectsNonPositiveValues()
    {
        Assert.Null(AudioTagReader.ParseReplayGainPeak("0"));
        Assert.Null(AudioTagReader.ParseReplayGainPeak("-0.5"));
        Assert.Equal(0.875, AudioTagReader.ParseReplayGainPeak("0.875"));
        Assert.Null(AudioTagReader.ValidateGainDb(double.NaN));
        Assert.Null(AudioTagReader.ValidateGainDb(double.PositiveInfinity));
        Assert.Null(AudioTagReader.ValidatePeak(0.0));
        Assert.Null(AudioTagReader.ValidatePeak(double.NaN));
        Assert.Equal(-6.5, AudioTagReader.ParseReplayGainDb(" -6.5 dB "));
    }

    [Fact]
    public void ApplyReplayGain_IgnoresNonFinite_ClampsDb_AndLimitsPeaks()
    {
        // NaN / Infinity leave samples completely untouched
        short[] untouched = [1000, -1000, 2000, -2000];
        CrossfadingAudioConverter.ApplyReplayGain(untouched, double.NaN, 0.5);
        CrossfadingAudioConverter.ApplyReplayGain(untouched, double.PositiveInfinity, 0.5);
        CrossfadingAudioConverter.ApplyReplayGain(untouched, double.NegativeInfinity, 0.5);
        Assert.Equal([1000, -1000, 2000, -2000], untouched);

        // Positive dB with tag peak 0.5 limits gain to 2.0 (+6.02 dB) even when gainDb is +12 dB
        short[] peakLimited = [5000, -5000];
        CrossfadingAudioConverter.ApplyReplayGain(peakLimited, 12.0, 0.5);
        Assert.Equal([10000, -10000], peakLimited);

        // Huge +100 dB with missing peak tag still prevents clipping
        short[] clampedAndProtected = [20000, -20000];
        CrossfadingAudioConverter.ApplyReplayGain(clampedAndProtected, 100.0, null);
        Assert.Equal([32767, -32767], clampedAndProtected);

        // Huge -100 dB is clamped to -24 dB (not silenced to 0)
        short[] clampedNeg = [10000, -10000];
        CrossfadingAudioConverter.ApplyReplayGain(clampedNeg, -100.0, null);
        short expectedNeg = (short)Math.Round(10000 * Math.Pow(10.0, -24.0 / 20.0));
        Assert.Equal([expectedNeg, (short)-expectedNeg], clampedNeg);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(2, 0)]
    [InlineData(3, 0)]
    [InlineData(4, 2)]
    [InlineData(5, 2)]
    [InlineData(6, 2)]
    [InlineData(7, 2)]
    [InlineData(8, 4)]
    public void BytesToShorts_FloorsToWholeStereoFrames(int byteLength, int expectedShorts)
    {
        var bytes = new byte[byteLength];
        for (int i = 0; i < byteLength; i++)
            bytes[i] = (byte)(i + 1);

        var shorts = CrossfadingAudioConverter.BytesToShorts(bytes);
        Assert.Equal(expectedShorts, shorts.Length);
        Assert.Equal(0, shorts.Length % 2);
    }

    [Fact]
    public void ParseCdTextBuffer_HandlesOutOfOrderTrackNum_Repeat09_Cp1252_AndUnterminatedTrailing()
    {
        // 4-byte header + 3 packs (18 bytes each)
        var buf = new byte[4 + 3 * 18];
        int dataLen = 3 * 18 + 2;
        buf[0] = (byte)(dataLen >> 8);
        buf[1] = (byte)(dataLen & 0xFF);

        // Pack 0: TITLE track 1, CP-1252 smart quotes 0x93/0x94, then track 2 = 0x09 (repeat)
        buf[4] = 0x80; // TITLE
        buf[5] = 1;    // track 1
        buf[7] = 0x00; // block 0, charPos 0
        byte[] p0 = [0x93, (byte)'H', (byte)'i', 0x94, 0x00, 0x09, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
        Array.Copy(p0, 0, buf, 8, 12);

        // Pack 1: out-of-order TITLE track 7 (unterminated at end of buffer)
        buf[22] = 0x80; // TITLE
        buf[23] = 7;    // jump straight to track 7
        buf[25] = 0x00; // block 0, charPos 0
        var p1 = System.Text.Encoding.ASCII.GetBytes("FinalTrack!!");
        Array.Copy(p1, 0, buf, 26, 12);

        // Pack 2: PERFORMER track 1, trailing unterminated
        buf[40] = 0x81; // PERFORMER
        buf[41] = 1;
        buf[43] = 0x00;
        var p2 = System.Text.Encoding.ASCII.GetBytes("Artist");
        Array.Copy(p2, 0, buf, 44, p2.Length);

        var dict = CdAudioDevice.ParseCdTextBuffer(buf);
        Assert.Equal("\u201CHi\u201D", dict["TITLE1"]);
        Assert.Equal("\u201CHi\u201D", dict["TITLE2"]);
        Assert.Equal("FinalTrack!!", dict["TITLE7"]);
        Assert.Equal("Artist", dict["PERFORMER1"]);
    }

    [Fact]
    public void TryReadCdaTrackNumber_ReadsRiffHeaderOffset22_NotFilenameDigits()
    {
        using var tmp = new TempDirectory();
        var header = new byte[44];
        System.Text.Encoding.ASCII.GetBytes("RIFF").CopyTo(header, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), 36);
        System.Text.Encoding.ASCII.GetBytes("CDDA").CopyTo(header, 8);
        System.Text.Encoding.ASCII.GetBytes("fmt ").CopyTo(header, 12);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16, 4), 24);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(20, 2), 1); // format version
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(22, 2), 3); // real track number = 3

        // Filename has misleading digits ("2024_Track03.cda" would scrape to 202403)
        var cdaPath = tmp.CreateFile("2024_Track03.cda", header);

        Assert.True(CdAudioDevice.TryReadCdaTrackNumber(cdaPath, out int trackNum));
        Assert.Equal(3, trackNum);

        var tag = AudioTagReader.Read(cdaPath);
        Assert.Equal("CD-DA", tag.Format);
        Assert.Equal(1411, tag.BitrateKbps);
        Assert.Equal(3, tag.TrackNumber);
        Assert.Equal(TimeSpan.Zero, tag.Duration);

        var rg = AudioTagReader.ReadReplayGainInfo(cdaPath);
        Assert.Null(rg.TrackGainDb);
        Assert.Null(rg.AlbumGainDb);
    }

    [Fact]
    public void CdAudioDevice_TryParseTrackRange_RejectsDataTracksAndBoundsByLeadOut()
    {
        // TOC: Track 1 (audio, LBA 0), Track 2 (data control=0x04, LBA 10000), Lead-out 0xAA (LBA 20000)
        var toc = new byte[4 + 3 * 8];
        int dataLen = 3 * 8 + 2;
        toc[0] = (byte)(dataLen >> 8);
        toc[1] = (byte)(dataLen & 0xFF);
        toc[2] = 1;
        toc[3] = 2;

        // Track 1: audio (control 0x00), LBA 0
        toc[4 + 1] = 0x10; // ADR=1, Control=0 (audio)
        toc[4 + 2] = 1;
        BinaryPrimitives.WriteInt32BigEndian(toc.AsSpan(4 + 4, 4), 0);

        // Track 2: data (control 0x04), LBA 21400 (after 11400-sector inter-session gap)
        toc[12 + 1] = 0x14; // ADR=1, Control=4 (data)
        toc[12 + 2] = 2;
        BinaryPrimitives.WriteInt32BigEndian(toc.AsSpan(12 + 4, 4), 21400);

        // Lead-out 0xAA, LBA 30000
        toc[20 + 1] = 0x14;
        toc[20 + 2] = 0xAA;
        BinaryPrimitives.WriteInt32BigEndian(toc.AsSpan(20 + 4, 4), 30000);

        // Audio track 1 succeeds and flags followedByDataTrack
        Assert.True(CdAudioDevice.TryParseTrackRange(toc, 1, out int start, out int end, out bool followedByData));
        Assert.Equal(0, start);
        Assert.Equal(21400, end);
        Assert.True(followedByData);

        // Data track 2 is rejected
        Assert.False(CdAudioDevice.TryParseTrackRange(toc, 2, out _, out _, out _));

        // Lead-out 0xAA is rejected
        Assert.False(CdAudioDevice.TryParseTrackRange(toc, 0xAA, out _, out _, out _));

        // FULL_TOC with Session 1 lead-out 0xA2 at MSF 02:15:25 = (135*75 + 25 - 150) = 10000 LBA
        var fullToc = new byte[4 + 2 * 11];
        int fullLen = 2 * 11 + 2;
        fullToc[0] = (byte)(fullLen >> 8);
        fullToc[1] = (byte)(fullLen & 0xFF);
        // Entry 0: Session 1, Track 1 (audio)
        fullToc[4 + 0] = 1;
        fullToc[4 + 1] = 0x10;
        fullToc[4 + 3] = 1;
        // Entry 1: Session 1, Lead-out 0xA2 at 02:15:25
        fullToc[15 + 0] = 1;
        fullToc[15 + 1] = 0x10;
        fullToc[15 + 3] = 0xA2;
        fullToc[15 + 8] = 2;
        fullToc[15 + 9] = 15;
        fullToc[15 + 10] = 25;

        Assert.True(CdAudioDevice.TryParseSessionLeadOutLba(fullToc, 1, out int leadOutLba));
        Assert.Equal(10000, leadOutLba);
    }
}
