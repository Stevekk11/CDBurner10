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
}
