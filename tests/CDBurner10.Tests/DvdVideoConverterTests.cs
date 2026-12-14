using CDBurner10.Core.Ripping;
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
            DvdChapterMode = CDBurner10.Core.Ripping.DvdChapterMode.EachChapterSeparately,
            DvdChapterNumber = 4,
            DvdUseReadBufferPipe = true
        };

        string json = System.Text.Json.JsonSerializer.Serialize(req, CDBurner10.Core.Lan.LanProtocol.JsonOptions);
        var restored = System.Text.Json.JsonSerializer.Deserialize<CDBurner10.Core.Lan.LanOperationRequest>(
            json,
            CDBurner10.Core.Lan.LanProtocol.JsonOptions);

        Assert.NotNull(restored);
        Assert.Equal(CDBurner10.Core.Ripping.DvdChapterMode.EachChapterSeparately, restored!.DvdChapterMode);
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
        Assert.Equal("30000000", args[args.IndexOf("-analyzeduration") + 1]);
        Assert.Equal("mpeg", args[args.IndexOf("-f") + 1]);
        Assert.DoesNotContain("dvdvideo", args);
        Assert.Equal("0:i:0x80", args[args.IndexOf("-map") + 1] == "0:v:0"
            ? args[args.LastIndexOf("-map") + 1]
            : "");
        Assert.Contains("language=ces", args);
    }

    [Fact]
    public void BuildFfmpegArguments_MapsAudioByStreamIdForMpegStreamsAndByOrdinalForDvdVideo()
    {
        var info = new DvdVideoInfo(
            TimeSpan.FromMinutes(90),
            720,
            576,
            [
                new DvdAudioTrack(1, 0, "ac3", 6, "eng", null, 0x80),
                new DvdAudioTrack(2, 1, "ac3", 6, "ces", null, 0x82)
            ],
            []);

        var engOpts = new DvdMp4Options { AudioOrdinal = 0 };
        var cesOpts = new DvdMp4Options { AudioOrdinal = 1 };

        // Direct dvdvideo demuxer uses IFO track ordinals.
        var dvdArgs = DvdVideoConverter.BuildFfmpegArguments(@"E:\", @"C:\out.mp4", info, cesOpts, "libx264");
        Assert.Contains("0:a:1", dvdArgs);
        Assert.DoesNotContain("0:i:0x82", dvdArgs);
        Assert.Equal("language=ces", dvdArgs[dvdArgs.IndexOf("-metadata:s:a:0") + 1]);

        // Piped MPEG-PS (Drive Read Buffer pipe) maps by physical substream ID so VOB packet order cannot swap languages.
        var pipedEngArgs = DvdVideoConverter.BuildFfmpegArguments(
            @"E:\", @"C:\out.mp4", info, engOpts, "libx264", isPipedMpegStream: true);
        Assert.Contains("0:i:0x80", pipedEngArgs);
        Assert.DoesNotContain("0:a:0", pipedEngArgs);
        Assert.Equal("language=eng", pipedEngArgs[pipedEngArgs.IndexOf("-metadata:s:a:0") + 1]);

        // Pre-walked .mpg (e.g. after subtitle OCR) also maps by StreamId and emits probe flags.
        var walkedCesArgs = DvdVideoConverter.BuildFfmpegArguments(
            @"C:\tmp\title.mpg", @"C:\out.mp4", info, cesOpts, "libx264", isPreWalkedMpegStream: true);
        Assert.Contains("0:i:0x82", walkedCesArgs);
        Assert.DoesNotContain("0:a:1", walkedCesArgs);
        Assert.Equal("30000000", walkedCesArgs[walkedCesArgs.IndexOf("-analyzeduration") + 1]);
        Assert.Equal("32000000", walkedCesArgs[walkedCesArgs.IndexOf("-probesize") + 1]);

        // Fallback when StreamId is unavailable.
        var fallbackInfo = info with
        {
            AudioTracks = [new DvdAudioTrack(0, 0, "ac3", 2, null, "Default audio", null)]
        };
        var fallbackArgs = DvdVideoConverter.BuildFfmpegArguments(
            @"E:\", @"C:\out.mp4", fallbackInfo, engOpts, "libx264", isPipedMpegStream: true);
        Assert.Contains("0:a:0", fallbackArgs);
    }

    [Fact]
    public void ParseProbeJson_AndBuildConcatManifestLines_PreserveVideoAndAudioStreamIds()
    {
        const string json = """
        {
          "format": { "duration": "120.0" },
          "streams": [
            { "index": 0, "id": "0x1e0", "codec_type": "video", "codec_name": "mpeg2video", "width": 720, "height": 576 },
            { "index": 1, "id": "0x80", "codec_type": "audio", "codec_name": "ac3", "channels": 6, "tags": { "language": "eng" } },
            { "index": 2, "id": "0x82", "codec_type": "audio", "codec_name": "ac3", "channels": 6, "tags": { "language": "ces" } }
          ]
        }
        """;

        var info = DvdVideoConverter.ParseProbeJson(json);
        Assert.Equal(0x1E0, info.VideoStreamId);
        Assert.Equal(0x80, info.AudioTracks[0].StreamId);
        Assert.Equal(0x82, info.AudioTracks[1].StreamId);

        var filtered = DvdVideoConverter.BuildConcatManifestLines(
            [@"C:\tmp\ch_001.mpg", @"C:\tmp\ch_002.mpg"],
            info.VideoStreamId,
            info.AudioTracks[1].StreamId);
        Assert.Equal(
            [
                "ffconcat version 1.0",
                "stream",
                "exact_stream_id 0x1E0",
                "stream",
                "exact_stream_id 0x82",
                "file 'C:\\tmp\\ch_001.mpg'",
                "file 'C:\\tmp\\ch_002.mpg'"
            ],
            filtered);

        var plain = DvdVideoConverter.BuildConcatManifestLines([@"C:\tmp\ch_001.mpg"], null, null);
        Assert.Equal(["file 'C:\\tmp\\ch_001.mpg'"], plain);
    }

    [Fact]
    public void BuildFfmpegArguments_RealFfmpeg_SelectsExactAudioStreamIdEvenWhenPacketOrderIsReversed()
    {
        if (!DvdVideoConverter.IsAvailable)
            return;

        string ffmpeg = DvdVideoConverter.FfmpegPath!;
        string ffprobe = DvdVideoConverter.FfprobePath!;
        using var tmp = new TempDirectory();
        string outMp4 = Path.Combine(tmp.Path, "selected.mp4");
        string partBoth = Path.Combine(tmp.Path, "both.mpg");

        static void RunTool(string exe, string[] toolArgs)
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            foreach (string a in toolArgs) psi.ArgumentList.Add(a);
            using var p = System.Diagnostics.Process.Start(psi)!;
            string err = p.StandardError.ReadToEnd();
            p.WaitForExit();
            Assert.True(p.ExitCode == 0, $"{Path.GetFileName(exe)} failed: {err}");
        }

        // Mux 0x80 (mono) then 0x81 (stereo) into an MPEG-PS file so packet order is [0x80, 0x81].
        RunTool(ffmpeg, [
            "-y", "-v", "error",
            "-f", "lavfi", "-i", "color=c=black:s=320x240:r=25:d=0.4",
            "-f", "lavfi", "-i", "anullsrc=r=48000:cl=mono:d=0.4",
            "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo:d=0.4",
            "-map", "0:v", "-map", "1:a", "-map", "2:a",
            "-c:v", "mpeg2video", "-c:a", "ac3",
            "-f", "dvd", partBoth
        ]);

        // Flip metadata in DvdVideoInfo as if IFO listed 0x81 (ces, stereo) at AudioOrdinal=0 while MPEG-PS packet order put 0x80 (eng, mono) first.
        var info = new DvdVideoInfo(
            TimeSpan.FromSeconds(1),
            720,
            576,
            [
                new DvdAudioTrack(1, 0, "ac3", 2, "ces", null, 0x81),
                new DvdAudioTrack(2, 1, "ac3", 1, "eng", null, 0x80)
            ],
            []);
        var options = new DvdMp4Options
        {
            AudioOrdinal = 0, // User picks track 0 ("ces", 0x81, stereo)
            Deinterlace = false,
            StereoDownmix = false
        };

        var buildArgs = DvdVideoConverter.BuildFfmpegArguments(
            partBoth, outMp4, info, options, "libx264", isPreWalkedMpegStream: true);
        buildArgs.Remove("-progress");
        buildArgs.Remove("pipe:1");
        buildArgs.Remove("-nostats");
        RunTool(ffmpeg, [.. buildArgs]);

        var probePsi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = ffprobe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        };
        foreach (string a in new[] { "-v", "error", "-select_streams", "a:0", "-show_entries", "stream=channels:stream_tags=language", "-of", "json", outMp4 })
            probePsi.ArgumentList.Add(a);
        using var probe = System.Diagnostics.Process.Start(probePsi)!;
        string json = probe.StandardOutput.ReadToEnd();
        probe.WaitForExit();
        Assert.Equal(0, probe.ExitCode);
        Assert.Contains("\"channels\": 2", json); // Proves 0x81 (stereo) was selected over 0x80 (mono) despite AudioOrdinal=0!
        Assert.Contains("\"language\": \"ces\"", json);
    }

    [Fact]
    public void UnfinalizedProbeSampleAndSummaryFormatting_Report20MbAndSectorCounts()
    {
        Assert.Equal(20L * 1024 * 1024, CDBurner10.Core.Ripping.UnfinalizedDvdReader.DefaultProbeSampleBytes);

        var readResult = new CDBurner10.Core.Ripping.UnfinalizedDvdReadResult(
            StartSector: 1840,
            EndSector: 1_900_000,
            SectorsWritten: 1_890_000,
            BytesWritten: 1_890_000L * 2048,
            SkippedUnreadableSectors: 128,
            Elapsed: TimeSpan.FromMinutes(7) + TimeSpan.FromSeconds(9));

        string unfinalizedSummary = DvdVideoConverter.FormatUnfinalizedReadSummary(readResult);
        Assert.Contains("1,890,000 MPEG-2 sectors", unfinalizedSummary);
        Assert.Contains("1,840..1,900,000", unfinalizedSummary);
        Assert.Contains("128 unreadable sector(s) skipped", unfinalizedSummary);
        Assert.Contains("00:07:09", unfinalizedSummary);

        var walkResult = new CDBurner10.Core.Ripping.DvdWalkResult(
            TitleNumber: 1,
            Parts: 11,
            BlocksWritten: 2_000_000,
            BytesWritten: 2_000_000L * 2048,
            Elapsed: TimeSpan.FromMinutes(8),
            BadSectorCount: 32,
            SkippedPrograms: 1);

        string walkSummary = DvdVideoConverter.FormatDvdWalkSummary(walkResult);
        Assert.Contains("Title 1", walkSummary);
        Assert.Contains("2,000,000 blocks", walkSummary);
        Assert.Contains("32 bad sector(s)", walkSummary);
        Assert.Contains("1 skipped program(s)", walkSummary);
    }
}
