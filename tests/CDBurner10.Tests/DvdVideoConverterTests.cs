using CDBurner10.Core.Dvd;

namespace CDBurner10.Tests;

public sealed class DvdVideoConverterTests
{
    [Fact]
    public void NormalizeSource_WhenVideoTsFolder_ReturnsDiscRoot()
    {
        using var tmp = new TempDirectory();
        string videoTs = Path.Combine(tmp.Path, "VIDEO_TS");
        Directory.CreateDirectory(videoTs);

        Assert.Equal(
            Path.GetFullPath(tmp.Path),
            DvdVideoConverter.NormalizeSource(videoTs));
    }

    [Fact]
    public void NormalizeSource_WhenDiscRoot_LeavesPathAlone()
    {
        using var tmp = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(tmp.Path, "VIDEO_TS"));

        Assert.Equal(
            Path.GetFullPath(tmp.Path),
            DvdVideoConverter.NormalizeSource(tmp.Path));
    }

    [Fact]
    public void ValidateSource_ThrowsForMissingPath()
    {
        string missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing.iso");
        Assert.Throws<InvalidOperationException>(() => DvdVideoConverter.ValidateSource(missing));
    }

    [Theory]
    [InlineData("eng", "English")]
    [InlineData("cze", "Czech")]
    [InlineData("slo", "Slovak")]
    [InlineData("deu", "German")]
    [InlineData("xx", "XX")]
    public void GetLanguageName_MapsDvdLanguageCodes(string code, string expected)
    {
        Assert.Equal(expected, DvdVideoConverter.GetLanguageName(code));
    }

    [Theory]
    [InlineData(1, "Mono")]
    [InlineData(2, "Stereo")]
    [InlineData(6, "5.1")]
    [InlineData(8, "7.1")]
    public void GetChannelName_MapsChannelCounts(int channels, string expected)
    {
        Assert.Equal(expected, DvdVideoConverter.GetChannelName(channels));
    }

    [Fact]
    public void GetLanguageName_HandlesMissingCode()
    {
        Assert.Equal("Unknown language", DvdVideoConverter.GetLanguageName(null));
        Assert.Equal("Unknown language", DvdVideoConverter.GetLanguageName(" "));
    }

    [Fact]
    public void ParseProbeJson_ParsesFormatStreamsAndTracks()
    {
        const string json = """
        {
          "format": { "duration": "5420.5" },
          "streams": [
            { "index": 0, "codec_type": "video", "codec_name": "mpeg2video", "width": 720, "height": 576 },
            { "index": 1, "codec_type": "audio", "codec_name": "ac3", "channels": 6, "tags": { "language": "eng" } },
            { "index": 2, "codec_type": "audio", "codec_name": "ac3", "channels": 2, "tags": { "language": "cze" } },
            { "index": 3, "id": "0x23", "codec_type": "subtitle", "codec_name": "dvd_subtitle", "tags": { "language": "cze" } }
          ]
        }
        """;

        var info = DvdVideoConverter.ParseProbeJson(json);

        Assert.Equal(TimeSpan.FromSeconds(5420.5), info.Duration);
        Assert.Equal(720, info.Width);
        Assert.Equal(576, info.Height);
        Assert.Equal(2, info.AudioTracks.Count);
        Assert.Equal("English • 5.1 AC3", info.AudioTracks[0].DisplayName);
        Assert.Equal("Czech • Stereo AC3", info.AudioTracks[1].DisplayName);
        Assert.Single(info.SubtitleTracks);
        Assert.Equal("Czech (DVD subtitles)", info.SubtitleTracks[0].DisplayName);
        Assert.Equal(0x23, info.SubtitleTracks[0].StreamId);
    }

    [Fact]
    public void ParseProbeJson_FallsBackToStreamDurationWhenFormatDurationMissing()
    {
        const string json = """
        {
          "format": { "duration": "N/A" },
          "streams": [
            { "index": 0, "codec_type": "video", "codec_name": "mpeg2video", "width": 720, "height": 480, "duration": "3600.25" }
          ]
        }
        """;

        var info = DvdVideoConverter.ParseProbeJson(json);
        Assert.Equal(TimeSpan.FromSeconds(3600.25), info.Duration);
    }

    [Fact]
    public void BuildFfmpegArguments_BurnsOcrSubtitleWithDeinterlaceAndAspectRatio()
    {
        var info = new DvdVideoInfo(
            TimeSpan.FromMinutes(90),
            720,
            576,
            [new DvdAudioTrack(1, 0, "ac3", 6, "eng", null)],
            [new DvdSubtitleTrack(2, 0, "dvd_subtitle", "cze")]);

        var options = new DvdMp4Options
        {
            TitleNumber = 2,
            AudioOrdinal = 0,
            SubtitleOrdinal = 0,
            Crf = 18,
            Preset = "slow",
            StereoDownmix = false,
            Deinterlace = true,
            AspectRatio = DvdMp4AspectRatio.Standard4x3,
            MaxDuration = TimeSpan.FromSeconds(30)
        };

        var args = DvdVideoConverter.BuildFfmpegArguments(
            @"C:\movie.iso", @"C:\movie.mp4", info, options,
            subtitleSrtPath: @"C:\temp\subtitles.srt");

        Assert.Contains("-title", args);
        Assert.Equal("2", args[args.IndexOf("-title") + 1]);
        Assert.Equal(
            "bwdif=0:-1:1,subtitles='C\\:/temp/subtitles.srt',setdar=4/3",
            args[args.IndexOf("-vf") + 1]);
        Assert.Equal("4:3", args[args.IndexOf("-aspect") + 1]);
        Assert.Equal("384k", args[args.IndexOf("-b:a") + 1]);
        Assert.DoesNotContain("-ac", args);
        Assert.Equal("30", args[args.IndexOf("-t") + 1]);
        Assert.Equal(@"C:\movie.mp4", args[^1]);
    }

    [Fact]
    public void BuildFfmpegArguments_WithoutSubtitles_UsesBwdifAndStereo192k()
    {
        var info = new DvdVideoInfo(
            TimeSpan.FromMinutes(90),
            720,
            480,
            [new DvdAudioTrack(1, 0, "ac3", 6, "eng", null)],
            []);

        var options = new DvdMp4Options
        {
            StereoDownmix = true,
            Deinterlace = true
        };

        var args = DvdVideoConverter.BuildFfmpegArguments(@"C:\movie.iso", @"C:\movie.mp4", info, options);

        Assert.DoesNotContain("-title", args);
        Assert.Equal("bwdif=0:-1:1", args[args.IndexOf("-vf") + 1]);
        Assert.Equal("192k", args[args.IndexOf("-b:a") + 1]);
        Assert.Equal("2", args[args.IndexOf("-ac") + 1]);
    }

    [Fact]
    public void BuildFfmpegArguments_MapsSelectableOcrSubtitleAsMovText()
    {
        var info = new DvdVideoInfo(
            TimeSpan.FromMinutes(90),
            720,
            576,
            [new DvdAudioTrack(1, 0, "ac3", 2, "eng", null)],
            [new DvdSubtitleTrack(3, 0, "dvd_subtitle", "eng", 0x24)]);
        var options = new DvdMp4Options
        {
            SubtitleOrdinal = 0,
            SubtitleOutputMode = DvdMp4SubtitleOutputMode.SelectableTrack
        };

        var args = DvdVideoConverter.BuildFfmpegArguments(
            @"C:\movie.mpg", @"C:\movie.mp4", info, options,
            isPreWalkedMpegStream: true,
            subtitleSrtPath: @"C:\temp\subtitles.srt");

        Assert.Equal(@"C:\temp\subtitles.srt", args[args.IndexOf("-i", args.IndexOf("-i") + 1) + 1]);
        Assert.Contains("1:s:0", args);
        Assert.Equal("mov_text", args[args.IndexOf("-c:s") + 1]);
        Assert.Equal("language=eng", args[args.IndexOf("-metadata:s:s:0") + 1]);
    }

    [Fact]
    public void CreateSrt_UsesRecognizerAndFormatsOrderedTimestampedCues()
    {
        using var recognizer = new FakeTextRecognizer(path => path switch
        {
            "later.png" => " first line \r\n second line ",
            "earlier.png" => "earlier cue",
            _ => string.Empty
        });
        var cues = new[]
        {
            new VobSubOcrCue(TimeSpan.FromMilliseconds(1234), TimeSpan.FromMilliseconds(3200), "later.png"),
            new VobSubOcrCue(TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), "earlier.png")
        };

        string srt = VobSubOcr.CreateSrt(cues, recognizer);

        Assert.Equal(
            "1\r\n00:00:00,500 --> 00:00:01,000\r\nearlier cue\r\n\r\n" +
            "2\r\n00:00:01,234 --> 00:00:03,200\r\nfirst line\nsecond line\r\n\r\n",
            srt);
        Assert.Equal(2, recognizer.CallCount);
    }

    [Fact]
    public void CreateSrt_ThrowsWhenRecognizerProducesNoUsableCues()
    {
        using var recognizer = new FakeTextRecognizer(_ => " \r\n ");
        var cues = new[]
        {
            new VobSubOcrCue(TimeSpan.Zero, TimeSpan.FromSeconds(1), "empty.png")
        };

        var error = Assert.Throws<InvalidOperationException>(() => VobSubOcr.CreateSrt(cues, recognizer));

        Assert.Contains("did not recognize any usable text", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConvertAsync_CleansVobSubWorkspaceOnFailureOrCancellation(bool cancel)
    {
        Assert.True(DvdVideoConverter.IsAvailable);
        using var source = new TempDirectory();
        string mpegPath = Path.Combine(source.Path, "test.mpg");
        File.WriteAllText(mpegPath, "not a real program stream");
        var info = new DvdVideoInfo(
            TimeSpan.FromSeconds(10),
            720,
            576,
            [],
            [new DvdSubtitleTrack(2, 0, "dvd_subtitle", "eng", 0x20)])
        {
            IsPreWalkedStream = true
        };
        var options = new DvdMp4Options { SubtitleOrdinal = 0 };
        string[] existingWorkspaces = Directory.GetDirectories(
            Path.GetTempPath(), "cdburner10_vobsub_*");
        using var cancellation = new CancellationTokenSource();
        if (cancel)
            cancellation.Cancel();

        await Assert.ThrowsAnyAsync<Exception>(() => DvdVideoConverter.ConvertAsync(
            mpegPath,
            Path.Combine(source.Path, "output.mp4"),
            info,
            options,
            ct: cancellation.Token));

        string[] remainingWorkspaces = Directory.GetDirectories(
            Path.GetTempPath(), "cdburner10_vobsub_*");
        Assert.Empty(remainingWorkspaces.Except(existingWorkspaces, StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void FfmpegToolDiscovery_FindsInstalledFfmpeg()
    {
        Assert.True(DvdVideoConverter.IsAvailable);
        Assert.True(File.Exists(DvdVideoConverter.FfmpegPath));
        Assert.True(File.Exists(DvdVideoConverter.FfprobePath));
    }

    [Theory]
    [InlineData("E", "E:")]
    [InlineData("e:", "E:")]
    [InlineData(@"E:\", "E:")]
    [InlineData(@"\\.\e:", "E:")]
    public void NormalizeSource_NormalizesOpticalDrivePaths(string input, string expected)
    {
        Assert.Equal(expected, DvdVideoConverter.NormalizeSource(input));
    }

    [Fact]
    public void BuildFfmpegArguments_SupportsHardwareEncoders()
    {
        var info = new DvdVideoInfo(
            TimeSpan.FromMinutes(90),
            720,
            576,
            [new DvdAudioTrack(1, 0, "ac3", 2, "eng", null)],
            []);
        var options = new DvdMp4Options { Crf = 21, Encoder = DvdVideoEncoder.Auto };

        var mfArgs = DvdVideoConverter.BuildFfmpegArguments(@"E:\", @"C:\out.mp4", info, options, "h264_mf");
        Assert.Equal("h264_mf", mfArgs[mfArgs.IndexOf("-c:v") + 1]);
        Assert.Equal("quality", mfArgs[mfArgs.IndexOf("-rate_control") + 1]);
        Assert.Equal("75", mfArgs[mfArgs.IndexOf("-quality") + 1]);

        var nvencArgs = DvdVideoConverter.BuildFfmpegArguments(@"E:\", @"C:\out.mp4", info, options, "h264_nvenc");
        Assert.Equal("h264_nvenc", nvencArgs[nvencArgs.IndexOf("-c:v") + 1]);
        Assert.Equal("21", nvencArgs[nvencArgs.IndexOf("-cq") + 1]);

        var swArgs = DvdVideoConverter.BuildFfmpegArguments(@"E:\", @"C:\out.mp4", info, options, "libx264");
        Assert.Equal("libx264", swArgs[swArgs.IndexOf("-c:v") + 1]);
        Assert.Equal("21", swArgs[swArgs.IndexOf("-crf") + 1]);
    }

    [Fact]
    public void DetectHardwareEncoder_DetectsWorkingGpuEncoderOnHost()
    {
        string? encoder = DvdVideoConverter.DetectHardwareEncoder();
        Assert.NotNull(encoder);
        Assert.StartsWith("h264_", encoder);
    }

    [Fact]
    public void BuildReadSpeedPresets_GeneratesMediaAppropriateSpeeds()
    {
        var cdSpeeds = CDBurner10.Core.Burning.DriveModel.BuildReadSpeedPresets(8467, CDBurner10.Core.Burning.OpticalDiscType.CdRom);
        Assert.Equal("Maximum", cdSpeeds[0].DisplayText);
        Assert.Equal(0, cdSpeeds[0].SpeedKBps);
        Assert.Equal(8467, cdSpeeds[1].SpeedKBps);
        Assert.Contains(cdSpeeds, s => s.SpeedRatio == 4);
        Assert.Contains(cdSpeeds, s => s.SpeedRatio == 8);
        Assert.DoesNotContain(cdSpeeds, s => s.SpeedRatio > 52);

        var dvdSpeeds = CDBurner10.Core.Burning.DriveModel.BuildReadSpeedPresets(22160, CDBurner10.Core.Burning.OpticalDiscType.DvdRom);
        Assert.Equal("Maximum", dvdSpeeds[0].DisplayText);
        Assert.Equal(22160, dvdSpeeds[1].SpeedKBps);
        Assert.Contains(dvdSpeeds, s => s.SpeedRatio == 8);
        Assert.Contains(dvdSpeeds, s => s.SpeedRatio == 4);
        Assert.DoesNotContain(dvdSpeeds, s => s.SpeedRatio > 24);

        var fallbackDvd = CDBurner10.Core.Burning.DriveModel.BuildReadSpeedPresets(0, CDBurner10.Core.Burning.OpticalDiscType.DvdRom);
        Assert.True(fallbackDvd.Count > 1);
        Assert.Equal(0, new DvdMp4Options().ReadSpeedKBps);
    }

    private sealed class FakeTextRecognizer(Func<string, string> recognize) : IVobSubTextRecognizer
    {
        public int CallCount { get; private set; }

        public string Recognize(string imagePath)
        {
            CallCount++;
            return recognize(imagePath);
        }

        public void Dispose()
        {
        }
    }
}
