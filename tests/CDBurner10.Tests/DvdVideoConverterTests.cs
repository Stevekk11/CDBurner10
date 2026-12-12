using CDBurner10.Core.Dvd;

namespace CDBurner10.Tests;

public sealed class DvdVideoConverterTests
{
    [Fact]
    public void NormalizeSource_NormalizesVideoTsAndDiscRoot()
    {
        using var tmp = new TempDirectory();
        string videoTs = Path.Combine(tmp.Path, "VIDEO_TS");
        Directory.CreateDirectory(videoTs);
        string expected = Path.GetFullPath(tmp.Path);

        Assert.Equal(expected, DvdVideoConverter.NormalizeSource(videoTs));
        Assert.Equal(expected, DvdVideoConverter.NormalizeSource(tmp.Path));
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
    [InlineData("xx", "XX")]
    [InlineData(null, "Unknown language")]
    [InlineData(" ", "Unknown language")]
    public void GetLanguageName_MapsDvdLanguageCodes(string? code, string expected) =>
        Assert.Equal(expected, DvdVideoConverter.GetLanguageName(code));

    [Theory]
    [InlineData(1, "Mono")]
    [InlineData(2, "Stereo")]
    [InlineData(6, "5.1")]
    [InlineData(8, "7.1")]
    public void GetChannelName_MapsChannelCounts(int channels, string expected) =>
        Assert.Equal(expected, DvdVideoConverter.GetChannelName(channels));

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
            { "index": 3, "codec_type": "subtitle", "codec_name": "dvd_subtitle", "tags": { "language": "cze" } }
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
    public void BuildFfmpegArguments_DeinterlacesAndOverlaysSubtitlesSafely()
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
            MaxDuration = TimeSpan.FromSeconds(30)
        };

        var args = DvdVideoConverter.BuildFfmpegArguments(@"C:\movie.iso", @"C:\movie.mp4", info, options);

        Assert.Contains("-title", args);
        Assert.Equal("2", args[args.IndexOf("-title") + 1]);
        Assert.Contains("-filter_complex", args);
        Assert.Equal("[0:v]bwdif=0:-1:1[v0];[v0][0:s:0]overlay=eof_action=pass[v]", args[args.IndexOf("-filter_complex") + 1]);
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

        var cappedSingleLayerDvd = CDBurner10.Core.Burning.DriveModel.BuildReadSpeedPresets(
            22160,
            CDBurner10.Core.Burning.OpticalDiscType.DvdRom,
            capSingleLayerDvdAt12x: true);
        Assert.Equal(0, cappedSingleLayerDvd[0].SpeedKBps);
        Assert.Equal(CDBurner10.Core.Burning.DriveModel.SingleLayerDvdMaximumReadSpeedKBps, cappedSingleLayerDvd[1].SpeedKBps);
        Assert.DoesNotContain(cappedSingleLayerDvd, s => s.SpeedKBps > 16620);

        var cappedFallbackDvd = CDBurner10.Core.Burning.DriveModel.BuildReadSpeedPresets(
            0,
            CDBurner10.Core.Burning.OpticalDiscType.DvdRom,
            capSingleLayerDvdAt12x: true);
        Assert.Equal(16620, cappedFallbackDvd[1].SpeedKBps);

        var capped8xDriveDvd = CDBurner10.Core.Burning.DriveModel.BuildReadSpeedPresets(
            11080,
            CDBurner10.Core.Burning.OpticalDiscType.DvdRom,
            capSingleLayerDvdAt12x: true);
        Assert.Equal(11080, capped8xDriveDvd[1].SpeedKBps);

        var dualLayerDvd = CDBurner10.Core.Burning.DriveModel.BuildReadSpeedPresets(
            16620,
            CDBurner10.Core.Burning.OpticalDiscType.DvdRom,
            capSingleLayerDvdAt12x: false);
        Assert.Equal(16620, dualLayerDvd[1].SpeedKBps);
        Assert.DoesNotContain(dualLayerDvd, s => s.SpeedKBps > 16620);
    }

    [Fact]
    public void BuildFfmpegArguments_EmitsChapterRangeAndConcatDemuxerFlags()
    {
        var info = new DvdVideoInfo(
            TimeSpan.FromMinutes(63),
            720,
            576,
            [new DvdAudioTrack(1, 0, "ac3", 2, "ces", null)],
            []);

        var singleChapterArgs = DvdVideoConverter.BuildFfmpegArguments(
            @"E:\",
            @"C:\ch2.mp4",
            info,
            new DvdMp4Options { TitleNumber = 1, ChapterNumber = 2 },
            "libx264");

        Assert.Equal("2", singleChapterArgs[singleChapterArgs.IndexOf("-chapter_start") + 1]);
        Assert.Equal("2", singleChapterArgs[singleChapterArgs.IndexOf("-chapter_end") + 1]);

        var concatArgs = DvdVideoConverter.BuildFfmpegArguments(
            @"C:\tmp\concat.txt",
            @"C:\all.mp4",
            info,
            new DvdMp4Options { TitleNumber = 1 },
            "libx264",
            isConcatDemuxer: true);

        Assert.Contains("-f", concatArgs);
        Assert.Equal("concat", concatArgs[concatArgs.IndexOf("-f") + 1]);
        Assert.DoesNotContain("dvdvideo", concatArgs);
        Assert.Equal(@"C:\tmp\concat.txt", concatArgs[concatArgs.IndexOf("-i") + 1]);
    }

    [Fact]
    public void ParseProbeJson_ParsesChaptersAndShiftsMultiPgcSrtOffsets()
    {
        const string json = """
        {
          "format": { "duration": "840.5" },
          "streams": [
            { "index": 0, "codec_type": "video", "codec_name": "mpeg2video", "width": 720, "height": 576 }
          ],
          "chapters": [
            { "id": 0, "start_time": "0.000000", "end_time": "420.000000" },
            { "id": 1, "start_time": "420.000000", "end_time": "840.500000" }
          ]
        }
        """;

        var info = DvdVideoConverter.ParseProbeJson(json);
        Assert.Equal(2, info.Chapters.Count);
        Assert.Equal(TimeSpan.FromSeconds(420), info.Chapters[0].Duration);
        Assert.Equal(TimeSpan.FromSeconds(420.5), info.Chapters[1].Duration);

        var sb = new System.Text.StringBuilder();
        const string srt = "1\n00:00:01,500 --> 00:00:04,000\nHello\n";
        int next = DvdVideoConverter.AppendShiftedSrtCues(srt, TimeSpan.FromMinutes(7), 5, sb);
        Assert.Equal(6, next);
        Assert.Contains("00:07:01,500 --> 00:07:04,000", sb.ToString());
    }

    [Fact]
    public void LanOperationRequest_RoundTripsChapterModeAndNumber()
    {
        var req = new CDBurner10.Core.Lan.LanOperationRequest
        {
            OperationType = CDBurner10.Core.Lan.LanOperationType.DvdToMp4,
            DvdTitleNumber = 1,
            DvdChapterMode = CDBurner10.Core.Burning.DvdChapterMode.EachChapterSeparately,
            DvdChapterNumber = 4,
            DvdUseReadBufferPipe = true
        };

        string json = System.Text.Json.JsonSerializer.Serialize(req, CDBurner10.Core.Lan.LanProtocol.JsonOptions);
        var restored = System.Text.Json.JsonSerializer.Deserialize<CDBurner10.Core.Lan.LanOperationRequest>(
            json,
            CDBurner10.Core.Lan.LanProtocol.JsonOptions);

        Assert.NotNull(restored);
        Assert.Equal(CDBurner10.Core.Burning.DvdChapterMode.EachChapterSeparately, restored!.DvdChapterMode);
        Assert.Equal(4, restored.DvdChapterNumber);
        Assert.True(restored.DvdUseReadBufferPipe);
        Assert.False(new DvdMp4Options().UseReadBufferPipe);
    }

    [Fact]
    public void BuildFfmpegArguments_WhenPipedMpegStream_EmitsPipeProbeFlags()
    {
        var info = new DvdVideoInfo(
            TimeSpan.FromMinutes(90),
            720,
            576,
            [new DvdAudioTrack(1, 0, "ac3", 2, "ces", null, 0x80)],
            []);

        var args = DvdVideoConverter.BuildFfmpegArguments(
            @"E:\",
            @"C:\out.mp4",
            info,
            new DvdMp4Options { TitleNumber = 1 },
            "libx264",
            isPipedMpegStream: true);

        Assert.Contains("pipe:0", args);
        Assert.Contains("-probesize", args);
        Assert.Equal("32000000", args[args.IndexOf("-probesize") + 1]);
        Assert.Equal("mpeg", args[args.IndexOf("-f") + 1]);
        Assert.DoesNotContain("dvdvideo", args);
    }
}
