using System.Diagnostics;
using CDBurner10.Core.BluRay;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Dvd;

namespace CDBurner10.Tests;

public sealed class BluRayVideoTests
{
    [Fact]
    public void TsMuxerToolDiscovery_FindsBundledTsMuxer()
    {
        TsMuxerService.ResetToolCache();
        Assert.True(TsMuxerService.IsAvailable);
        Assert.NotNull(TsMuxerService.TsMuxerPath);
        Assert.True(File.Exists(TsMuxerService.TsMuxerPath));
    }

    [Fact]
    public void ParseSourceJson_AndParseDiscJson_ExtractTracksAndTitles()
    {
        const string sourceJson = """
        {
          "format": 1,
          "program": "tsMuxeR",
          "source": "movie.mkv",
          "listing": "tracks",
          "tracks": [
            { "id": 1, "kind": "video", "type": "H.264", "codec": "V_MPEG4/ISO/AVC", "info": "Profile: High@4.1  Resolution: 1920:1080p  Frame rate: 23.976", "language": "und" },
            { "id": 2, "kind": "audio", "type": "AC3", "codec": "A_AC3", "info": "Channels: 6", "language": "ces", "delayMs": -5 },
            { "id": 3, "kind": "subtitle", "type": "SRT", "codec": "S_TEXT/UTF8", "info": "SRT", "language": "eng" }
          ],
          "durationSeconds": 5400.25
        }
        """;

        TsMuxerSourceInfo src = TsMuxerService.ParseSourceJson("movie.mkv", sourceJson);
        Assert.Equal(TimeSpan.FromSeconds(5400.25), src.Duration);
        Assert.Equal(3, src.Tracks.Count);
        Assert.Equal("V_MPEG4/ISO/AVC", src.Tracks[0].Codec);
        Assert.Equal(("ces", -5), (src.Tracks[1].Language, src.Tracks[1].DelayMs));

        const string discJson = """
        {
          "format": 1,
          "program": "tsMuxeR",
          "source": "test.iso",
          "listing": "titles",
          "disc": "Blu-ray",
          "titles": [
            { "number": 1, "playlist": "00000.mpls", "durationSeconds": 120.5, "chapterCount": 2, "audioLanguages": ["eng", "ces"], "main": true, "pictureLines": 1080 }
          ]
        }
        """;

        TsMuxerDiscInfo disc = TsMuxerService.ParseDiscJson("test.iso", discJson);
        Assert.Equal("Blu-ray", disc.DiscType);
        Assert.Single(disc.Titles);
        Assert.Equal("00000.mpls", disc.Titles[0].Playlist);
        Assert.True(disc.Titles[0].IsMain);
        Assert.Equal(1080, disc.Titles[0].PictureLines);
    }

    [Fact]
    public void BuildMetaContent_AndBuildBdmvToIsoArgs_FormatSpecCompliantArguments()
    {
        var tracks = new List<TsMuxerInputTrack>
        {
            new("V_MPEG4/ISO/AVC", @"D:\Videos\clip.mkv", TrackId: 1, IsH264: true),
            new("A_AC3", @"D:\Videos\clip.mkv", TrackId: 2, Language: "ces", DelayMs: 40),
            new("S_TEXT/UTF8", @"D:\Videos\clip.srt", Language: "eng", Fps: "23.976", IsSubtitleText: true, VideoWidth: 1920, VideoHeight: 1080)
        };

        string meta = TsMuxerService.BuildMetaContent(tracks, new TsMuxerBluRayMuxOptions
        {
            VolumeLabel = "LEGO\"MOVIE*2026",
            TargetDisc = BluRayDiscType.Bd50,
            MplsOffset = 2,
            M2tsOffset = 3
        });

        Assert.Contains("MUXOPT --no-pcr-on-video-pid --new-audio-pes --blu-ray", meta);
        Assert.Contains("--label=\"LEGOMOVIE2026\"", meta);
        Assert.Contains("--disc-size=bd50", meta);
        Assert.Contains("--mplsOffset=2 --m2tsOffset=3", meta);
        Assert.Contains("V_MPEG4/ISO/AVC, \"D:/Videos/clip.mkv\", track=1, insertSEI, contSPS", meta);
        Assert.Contains("A_AC3, \"D:/Videos/clip.mkv\", track=2, timeshift=40ms, lang=ces", meta);
        Assert.Contains("S_TEXT/UTF8, \"D:/Videos/clip.srt\", fps=23.976, font-name=\"Arial\", font-size=65", meta);

        IReadOnlyList<string> bdmvArgs = TsMuxerService.BuildBdmvToIsoArgs(
            @"D:\BD_ROOT",
            @"D:\out.iso",
            "MY_BD",
            BluRayDiscType.Bd25,
            keepExtraFiles: true);

        Assert.Equal(
            ["--bdmv-to-iso", "--label=MY_BD", "--disc-size=bd25", "--keep-extra-files", @"D:\BD_ROOT", @"D:\out.iso"],
            bdmvArgs);
    }

    [Fact]
    public void BluRayMediaProber_ChecksCompatibilityAndDiscCapacity()
    {
        var h264Video = new TsMuxerTrackInfo(1, "video", "H.264", "V_MPEG4/ISO/AVC", "1920:1080p", null);
        var vp9Video = new TsMuxerTrackInfo(1, "video", "VP9", "V_VP9", "1920:1080p", null);
        var media1080 = new DvdMediaInfo("a.mkv", TimeSpan.FromMinutes(90), 1920, 1080, 16.0 / 9.0, 1, 0, "1080p");
        var mediaCropped = new DvdMediaInfo("b.mkv", TimeSpan.FromMinutes(90), 1920, 800, 2.4, 1, 0, "800p");
        var bdOpts = new BluRayAuthoringOptions { Sources = [new DvdSourceVideo("a.mkv")] };

        Assert.True(BluRayMediaProber.CanMuxVideoDirectly(h264Video, media1080, bdOpts));
        Assert.False(BluRayMediaProber.CanMuxVideoDirectly(vp9Video, media1080, bdOpts));
        Assert.False(BluRayMediaProber.CanMuxVideoDirectly(h264Video, mediaCropped, bdOpts));

        var aacSource = new TsMuxerSourceInfo("a.mp4", TimeSpan.FromMinutes(10), [
            new TsMuxerTrackInfo(1, "audio", "AAC", "A_AAC", "", "eng")
        ]);
        var ac3Source = new TsMuxerSourceInfo("b.mkv", TimeSpan.FromMinutes(10), [
            new TsMuxerTrackInfo(1, "audio", "AC3", "A_AC3", "", "eng")
        ]);
        Assert.True(BluRayMediaProber.NeedsAudioTranscode(aacSource, DvdAudioSelection.FirstTrack));
        Assert.False(BluRayMediaProber.NeedsAudioTranscode(ac3Source, DvdAudioSelection.FirstTrack));

        int bitrate25 = BluRayMediaProber.CalculateVideoBitrateKbps(TimeSpan.FromHours(2), BluRayDiscType.Bd25, DvdQualityPreset.BestFit);
        int bitrate50 = BluRayMediaProber.CalculateVideoBitrateKbps(TimeSpan.FromHours(2), BluRayDiscType.Bd50, DvdQualityPreset.BestFit);
        Assert.InRange(bitrate25, 20000, 28000);
        Assert.Equal(28000, bitrate50);
    }

    [Fact]
    public void ValidateBdmvFolder_ValidatesDiscRootAndDirectBdmvFolder()
    {
        using var tmp = new TempDirectory();
        string bdmv = Path.Combine(tmp.Path, "BDMV");
        Directory.CreateDirectory(Path.Combine(bdmv, "PLAYLIST"));
        Directory.CreateDirectory(Path.Combine(bdmv, "STREAM"));

        Assert.False(BluRayVideoBurner.ValidateBdmvFolder(tmp.Path).IsValid);

        File.WriteAllBytes(Path.Combine(bdmv, "index.bdmv"), new byte[64]);
        File.WriteAllBytes(Path.Combine(bdmv, "MovieObject.bdmv"), new byte[32]);
        File.WriteAllBytes(Path.Combine(bdmv, "PLAYLIST", "00000.mpls"), new byte[128]);
        File.WriteAllBytes(Path.Combine(bdmv, "STREAM", "00000.m2ts"), new byte[192]);

        var fromRoot = BluRayVideoBurner.ValidateBdmvFolder(tmp.Path);
        Assert.True(fromRoot.IsValid);
        Assert.Equal(416, fromRoot.TotalBytes);
        Assert.Equal(Path.GetFullPath(tmp.Path), fromRoot.ResolvedRoot);

        var fromBdmv = BluRayVideoBurner.ValidateBdmvFolder(bdmv);
        Assert.True(fromBdmv.IsValid);
        Assert.Equal(Path.GetFullPath(tmp.Path), fromBdmv.ResolvedRoot);
    }

    [Fact]
    public async Task BluRayFromFileAuthorer_AndBurner_CreatePlayableUdf250IsoViaTsMuxer()
    {
        if (!TsMuxerService.IsAvailable || !DvdVideoConverter.IsAvailable)
            return;

        using var tmp = new TempDirectory();
        string inputMp4 = Path.Combine(tmp.Path, "sample.mp4");
        string srtPath = Path.Combine(tmp.Path, "sample.srt");
        string isoFromFile = Path.Combine(tmp.Path, "bluray_from_file.iso");
        string bdmvRoot = Path.Combine(tmp.Path, "bd_folder");
        string isoFromBdmv = Path.Combine(tmp.Path, "bluray_from_bdmv.iso");

        string ffmpeg = DvdVideoConverter.FfmpegPath!;
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        foreach (string arg in new[]
                 {
                     "-y", "-v", "error",
                     "-f", "lavfi", "-i", "testsrc=size=1920x1080:rate=24000/1001:duration=2",
                     "-f", "lavfi", "-i", "sine=f=440:sample_rate=48000:duration=2",
                     "-c:v", "libx264", "-pix_fmt", "yuv420p", "-profile:v", "high", "-level", "4.1",
                     "-x264-params", "bluray-compat=1:keyint=24:open-gop=0:slices=4",
                     "-c:a", "aac", "-b:a", "192k", "-ac", "2",
                     inputMp4
                 })
        {
            psi.ArgumentList.Add(arg);
        }

        using (var proc = Process.Start(psi)!)
        {
            string err = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();
            Assert.True(proc.ExitCode == 0, $"ffmpeg sample generation failed: {err}");
        }

        await File.WriteAllTextAsync(srtPath, "1\n00:00:00,100 --> 00:00:01,800\nCDBurner10 Blu-ray test\n");

        var authorer = new BluRayFromFileAuthorer();
        await authorer.SaveIsoAsync(new BluRayAuthoringOptions
        {
            Sources = [new DvdSourceVideo(inputMp4, srtPath)],
            TargetDisc = BluRayDiscType.Bd25,
            Standard = BluRayVideoStandard.Progressive1080p,
            Quality = DvdQualityPreset.BestFit,
            AudioSelection = DvdAudioSelection.FirstTrack,
            SubtitleMode = DvdSubtitleMode.ExternalSrt,
            VolumeName = "TEST_BD_ISO"
        }, isoFromFile);

        Assert.True(File.Exists(isoFromFile));
        Assert.True(new FileInfo(isoFromFile).Length > 100_000);

        TsMuxerDiscInfo isoInfo = await TsMuxerService.ProbeDiscAsync(isoFromFile);
        Assert.Equal("Blu-ray", isoInfo.DiscType);
        Assert.Single(isoInfo.Titles);
        Assert.Equal(1080, isoInfo.Titles[0].PictureLines);
        Assert.Contains("eng", isoInfo.Titles[0].AudioLanguages);

        // Also test BDMV folder -> ISO wrapping via BluRayVideoBurner
        string meta = TsMuxerService.BuildMetaContent(
            [
                new TsMuxerInputTrack("V_MPEG4/ISO/AVC", inputMp4, TrackId: 1, IsH264: true)
            ],
            new TsMuxerBluRayMuxOptions { VolumeLabel = "TEST_BD_DIR" });
        await TsMuxerService.RunMuxAsync(meta, bdmvRoot);

        var validation = BluRayVideoBurner.ValidateBdmvFolder(bdmvRoot);
        Assert.True(validation.IsValid);

        var burner = new BluRayVideoBurner();
        await burner.SaveIsoAsync(new BluRayVideoBurnOptions
        {
            BdmvDirectory = bdmvRoot,
            VolumeName = "TEST_BD_DIR",
            TargetDisc = BluRayDiscType.Bd25
        }, isoFromBdmv);

        Assert.True(File.Exists(isoFromBdmv));
        TsMuxerDiscInfo bdmvIsoInfo = await TsMuxerService.ProbeDiscAsync(isoFromBdmv);
        Assert.Equal("Blu-ray", bdmvIsoInfo.DiscType);
        Assert.Single(bdmvIsoInfo.Titles);
    }
}
