using CDBurner10.Core.Dvd;
using SkiaSharp;

namespace CDBurner10.Tests;

public sealed class DvdSubtitleOcrTests
{
    [Fact]
    public void ParseProbeJson_ParsesDvdSubtitleStreamId_IndependentlyOfOrdinal()
    {
        const string json = """
        {
          "format": { "duration": "120.0" },
          "streams": [
            { "index": 0, "codec_type": "video", "codec_name": "mpeg2video", "width": 720, "height": 576 },
            { "index": 1, "id": "0x23", "codec_type": "subtitle", "codec_name": "dvd_subtitle", "tags": { "language": "cze" } },
            { "index": 2, "id": "0x20", "codec_type": "subtitle", "codec_name": "dvd_subtitle", "tags": { "language": "eng" } }
          ]
        }
        """;

        var info = DvdVideoConverter.ParseProbeJson(json);

        Assert.Equal(2, info.SubtitleTracks.Count);
        Assert.Equal(0, info.SubtitleTracks[0].Ordinal);
        Assert.Equal(0x23, info.SubtitleTracks[0].StreamId);
        Assert.Equal(1, info.SubtitleTracks[1].Ordinal);
        Assert.Equal(0x20, info.SubtitleTracks[1].StreamId);
    }

    [Theory]
    [InlineData("0x20", 0x20)]
    [InlineData("0X2F", 0x2F)]
    [InlineData("33", 33)]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("invalid", null)]
    public void ParseFfprobeStreamId_ParsesHexAndDecimal(string? raw, int? expected)
    {
        Assert.Equal(expected, DvdSubtitleOcr.ParseFfprobeStreamId(raw));
    }

    [Fact]
    public void BuildFfmpegArguments_OcrBurnIn_UsesSubtitlesFilterWithDeinterlaceAndAspect()
    {
        var info = new DvdVideoInfo(
            TimeSpan.FromMinutes(10),
            720,
            576,
            [new DvdAudioTrack(1, 0, "ac3", 2, "eng", null)],
            [new DvdSubtitleTrack(2, 0, "dvd_subtitle", "eng", 0x20)]);

        var options = new DvdMp4Options
        {
            SubtitleOrdinal = 0,
            SubtitleOutputMode = DvdSubtitleOutputMode.BurnIn,
            Deinterlace = true,
            AspectRatio = DvdMp4AspectRatio.Widescreen16x9
        };

        string srtPath = @"C:\Temp\ocr_123\subtitles.srt";
        var args = DvdVideoConverter.BuildFfmpegArguments(
            @"D:\movie.mpg",
            @"D:\movie.mp4",
            info,
            options,
            videoEncoderOverride: "libx264",
            isPreWalkedMpegStream: true,
            ocrSrtPath: srtPath);

        Assert.DoesNotContain("-filter_complex", args);
        Assert.DoesNotContain("mov_text", args);

        int vfIdx = args.IndexOf("-vf");
        Assert.True(vfIdx >= 0 && vfIdx + 1 < args.Count);
        string vf = args[vfIdx + 1];
        Assert.StartsWith("bwdif=0:-1:1,subtitles='", vf);
        Assert.Contains(@"C\:/Temp/ocr_123/subtitles.srt", vf);
        Assert.EndsWith(",setdar=16/9", vf);
    }

    [Fact]
    public void BuildFfmpegArguments_OcrSelectableTrack_AddsSrtInputAndMovTextMetadata()
    {
        var info = new DvdVideoInfo(
            TimeSpan.FromMinutes(10),
            720,
            576,
            [new DvdAudioTrack(1, 0, "ac3", 2, "eng", null)],
            [new DvdSubtitleTrack(2, 0, "dvd_subtitle", "cze", 0x21)]);

        var options = new DvdMp4Options
        {
            SubtitleOrdinal = 0,
            SubtitleOutputMode = DvdSubtitleOutputMode.SelectableTrack,
            Deinterlace = false
        };

        string srtPath = @"C:\Temp\ocr_123\subtitles.srt";
        var args = DvdVideoConverter.BuildFfmpegArguments(
            @"D:\movie.mpg",
            @"D:\movie.mp4",
            info,
            options,
            videoEncoderOverride: "libx264",
            isPreWalkedMpegStream: true,
            ocrSrtPath: srtPath);

        Assert.Contains(srtPath, args);
        Assert.Contains("1:s:0", args);
        Assert.Contains("mov_text", args);
        Assert.Contains("language=cze", args);
        Assert.DoesNotContain("-filter_complex", args);
    }

    [Fact]
    public void BuildFfmpegArguments_NonOcrSubtitle_PreservesOverlayBehavior()
    {
        var info = new DvdVideoInfo(
            TimeSpan.FromMinutes(10),
            720,
            576,
            [new DvdAudioTrack(1, 0, "ac3", 2, "eng", null)],
            [new DvdSubtitleTrack(2, 0, "dvb_subtitle", "eng")]);

        var options = new DvdMp4Options
        {
            SubtitleOrdinal = 0,
            Deinterlace = true
        };

        var args = DvdVideoConverter.BuildFfmpegArguments(
            @"D:\movie.mpg",
            @"D:\movie.mp4",
            info,
            options,
            videoEncoderOverride: "libx264",
            isPreWalkedMpegStream: true,
            ocrSrtPath: null);

        Assert.Contains("-filter_complex", args);
        Assert.Contains("[0:v]bwdif=0:-1:1[v0];[v0][0:s:0]overlay=eof_action=pass[v]", args);
    }

    [Fact]
    public void PreprocessBitmapToPng_FlattensUpscalesAndAddsPadding()
    {
        using var bmp = new SKBitmap(20, 10, SKColorType.Bgra8888, SKAlphaType.Premul);
        bmp.Erase(SKColors.Transparent);
        bmp.SetPixel(5, 5, SKColors.White);

        byte[] png = DvdSubtitleOcr.PreprocessBitmapToPng(bmp);

        Assert.NotEmpty(png);
        using var decoded = SKBitmap.Decode(png);
        Assert.NotNull(decoded);
        Assert.Equal(20 * 3 + 40, decoded!.Width);
        Assert.Equal(10 * 3 + 40, decoded.Height);
    }

    [Fact]
    public void BuildSrtContent_FormatsCuesWithSrtTimestamps()
    {
        var cues = new[]
        {
            new OcrSubtitleCue(TimeSpan.FromMilliseconds(1500), TimeSpan.FromMilliseconds(4250), "Hello world"),
            new OcrSubtitleCue(TimeSpan.FromMinutes(65) + TimeSpan.FromMilliseconds(120), TimeSpan.FromMinutes(65) + TimeSpan.FromSeconds(3), "Line 1\nLine 2")
        };

        string srt = DvdSubtitleOcr.BuildSrtContent(cues);

        Assert.Contains("1\r\n00:00:01,500 --> 00:00:04,250\r\nHello world", srt.Replace("\n", "\r\n").Replace("\r\r\n", "\r\n"));
        Assert.Contains("01:05:00,120 --> 01:05:03,000", srt);
    }

    [Fact]
    public void ResolveTessdataDirectory_FindsConfiguredFolder_AndThrowsWhenMissing()
    {
        using var tmp = new TempDirectory();
        File.WriteAllBytes(Path.Combine(tmp.Path, "ces.traineddata"), [1, 2, 3]);

        string resolved = DvdSubtitleOcr.ResolveTessdataDirectory("ces", tmp.Path);
        Assert.Equal(tmp.Path, resolved);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            DvdSubtitleOcr.ResolveTessdataDirectory("nonexistent_lang_xyz", tmp.Path));
        Assert.Contains("nonexistent_lang_xyz.traineddata", ex.Message);
    }

    [Theory]
    [InlineData("en", "eng")]
    [InlineData("cze", "ces")]
    [InlineData("slo", "slk")]
    [InlineData("ger", "deu")]
    [InlineData("fre", "fra")]
    public void MapIsoLanguageToTesseract_MapsCommonCodes(string iso, string expected)
    {
        Assert.Equal(expected, DvdSubtitleOcr.MapIsoLanguageToTesseract(iso));
    }

    [Fact]
    public void Mpeg2TimestampUnwrappingStream_RoundTripsScrAndPts()
    {
        byte[] buf = new byte[16];
        buf[0] = 0x44;
        buf[2] = 0x04;
        buf[4] = 0x04;
        long expectedScr = 90_000L * 3600 + 12345; // ~1 hour
        Mpeg2TimestampUnwrappingStream.EncodeScr(buf, 0, expectedScr);
        Assert.Equal(expectedScr, Mpeg2TimestampUnwrappingStream.DecodeScr(buf, 0));

        byte[] ptsBuf = new byte[5];
        ptsBuf[0] = 0x21;
        long expectedPts = 90_000L * 5400 + 54321; // ~1.5 hours
        Mpeg2TimestampUnwrappingStream.EncodePts(ptsBuf, 0, expectedPts);
        Assert.Equal(expectedPts, Mpeg2TimestampUnwrappingStream.DecodePts(ptsBuf, 0));
    }

    [Fact]
    public void Mpeg2TimestampUnwrappingStream_UnwrapsCellPtsResetAcrossPacks()
    {
        static byte[] BuildPack(long scrTicks, long ptsTicks)
        {
            var pack = new byte[2048];
            pack[0] = 0x00;
            pack[1] = 0x00;
            pack[2] = 0x01;
            pack[3] = 0xBA;
            pack[4] = 0x44;
            pack[6] = 0x04;
            pack[8] = 0x04;
            pack[13] = 0x00; // 0 stuffing bytes
            Mpeg2TimestampUnwrappingStream.EncodeScr(pack, 4, scrTicks);

            // Private Stream 1 (0xBD) PES header at offset 14
            pack[14] = 0x00;
            pack[15] = 0x00;
            pack[16] = 0x01;
            pack[17] = 0xBD;
            pack[18] = 0x00;
            pack[19] = 0x10;
            pack[20] = 0x80;
            pack[21] = 0x80; // PTS only
            pack[22] = 0x05; // 5-byte PTS
            pack[23] = 0x21;
            Mpeg2TimestampUnwrappingStream.EncodePts(pack, 23, ptsTicks);
            return pack;
        }

        long pack1Scr = 90_000L * 600;       // 10:00.000
        long pack1Pts = 90_000L * 600 + 45_000;
        long pack2Scr = 0;                   // Cell reset to 00:00.000
        long pack2Pts = 18_000;              // 0.200s after reset

        byte[] raw = new byte[4096];
        Buffer.BlockCopy(BuildPack(pack1Scr, pack1Pts), 0, raw, 0, 2048);
        Buffer.BlockCopy(BuildPack(pack2Scr, pack2Pts), 0, raw, 2048, 2048);

        using var ms = new MemoryStream(raw);
        using var unwrapper = new Mpeg2TimestampUnwrappingStream(ms);
        byte[] output = new byte[4096];
        int total = 0;
        while (total < output.Length)
        {
            int n = unwrapper.Read(output, total, output.Length - total);
            if (n <= 0) break;
            total += n;
        }

        Assert.Equal(4096, total);
        Assert.Equal(pack1Pts, Mpeg2TimestampUnwrappingStream.DecodePts(output, 23));

        long unwrappedPack2Pts = Mpeg2TimestampUnwrappingStream.DecodePts(output, 2048 + 23);
        long expectedPack2Pts = pack1Scr + 3600 + pack2Pts; // 600s + 40ms + 200ms
        Assert.Equal(expectedPack2Pts, unwrappedPack2Pts);
    }
}
