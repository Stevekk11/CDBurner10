using CDBurner10.Core.Dvd;
using SkiaSharp;

namespace CDBurner10.Tests;

public sealed class DvdSubtitleOcrTests
{
    private static DvdVideoInfo CreateInfo(string codec = "dvd_subtitle", string? lang = "eng", int? streamId = 0x20) =>
        new(
            TimeSpan.FromMinutes(10),
            720,
            576,
            [new DvdAudioTrack(1, 0, "ac3", 2, "eng", null)],
            [new DvdSubtitleTrack(2, 0, codec, lang, streamId)]);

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
        Assert.Equal((0, 0x23), (info.SubtitleTracks[0].Ordinal, info.SubtitleTracks[0].StreamId));
        Assert.Equal((1, 0x20), (info.SubtitleTracks[1].Ordinal, info.SubtitleTracks[1].StreamId));
    }

    [Theory]
    [InlineData("0x20", 0x20)]
    [InlineData("33", 33)]
    [InlineData("invalid", null)]
    public void ParseFfprobeStreamId_ParsesHexAndDecimal(string? raw, int? expected) =>
        Assert.Equal(expected, DvdSubtitleOcr.ParseFfprobeStreamId(raw));

    [Fact]
    public void BuildFfmpegArguments_OcrBurnIn_UsesSubtitlesFilterWithDeinterlaceAndAspect()
    {
        var options = new DvdMp4Options
        {
            SubtitleOrdinal = 0,
            SubtitleOutputMode = DvdSubtitleOutputMode.BurnIn,
            Deinterlace = true,
            AspectRatio = DvdMp4AspectRatio.Widescreen16x9
        };

        var args = DvdVideoConverter.BuildFfmpegArguments(
            @"D:\movie.mpg",
            @"D:\movie.mp4",
            CreateInfo(),
            options,
            videoEncoderOverride: "libx264",
            isPreWalkedMpegStream: true,
            ocrSrtPath: @"C:\Temp\ocr_123\subtitles.srt");

        Assert.DoesNotContain("-filter_complex", args);
        Assert.DoesNotContain("mov_text", args);

        string vf = args[args.IndexOf("-vf") + 1];
        Assert.StartsWith("bwdif=0:-1:1,subtitles='", vf);
        Assert.Contains(@"C\:/Temp/ocr_123/subtitles.srt", vf);
        Assert.EndsWith(",setdar=16/9", vf);
    }

    [Fact]
    public void BuildFfmpegArguments_OcrSelectableTrack_AddsSrtInputAndMovTextMetadata()
    {
        const string srtPath = @"C:\Temp\ocr_123\subtitles.srt";
        var options = new DvdMp4Options
        {
            SubtitleOrdinal = 0,
            SubtitleOutputMode = DvdSubtitleOutputMode.SelectableTrack,
            Deinterlace = false
        };

        var args = DvdVideoConverter.BuildFfmpegArguments(
            @"D:\movie.mpg",
            @"D:\movie.mp4",
            CreateInfo(lang: "cze", streamId: 0x21),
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
        var args = DvdVideoConverter.BuildFfmpegArguments(
            @"D:\movie.mpg",
            @"D:\movie.mp4",
            CreateInfo(codec: "dvb_subtitle", streamId: null),
            new DvdMp4Options { SubtitleOrdinal = 0, Deinterlace = true },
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

        using var decoded = SKBitmap.Decode(png);
        Assert.NotNull(decoded);
        Assert.Equal((20 * 3 + 40, 10 * 3 + 40), (decoded!.Width, decoded.Height));
    }

    [Fact]
    public void BuildSrtContent_FormatsCuesWithSrtTimestamps()
    {
        string srt = DvdSubtitleOcr.BuildSrtContent([
            new OcrSubtitleCue(TimeSpan.FromMilliseconds(1500), TimeSpan.FromMilliseconds(4250), "Hello world"),
            new OcrSubtitleCue(TimeSpan.FromMinutes(65) + TimeSpan.FromMilliseconds(120), TimeSpan.FromMinutes(65) + TimeSpan.FromSeconds(3), "Line 1\nLine 2")
        ]);

        Assert.Contains("00:00:01,500 --> 00:00:04,250", srt);
        Assert.Contains("01:05:00,120 --> 01:05:03,000", srt);
        Assert.Contains("Hello world", srt);
    }

    [Fact]
    public void ResolveTessdataDirectory_FindsConfiguredFolder_AndThrowsWhenMissing()
    {
        using var tmp = new TempDirectory();
        File.WriteAllBytes(Path.Combine(tmp.Path, "ces.traineddata"), [1, 2, 3]);

        Assert.Equal(tmp.Path, DvdSubtitleOcr.ResolveTessdataDirectory("ces", tmp.Path));
        var ex = Assert.Throws<InvalidOperationException>(() =>
            DvdSubtitleOcr.ResolveTessdataDirectory("nonexistent_lang_xyz", tmp.Path));
        Assert.Contains("nonexistent_lang_xyz.traineddata", ex.Message);
    }

    [Theory]
    [InlineData("en", "eng")]
    [InlineData("cze", "ces")]
    [InlineData("slo", "slk")]
    public void MapIsoLanguageToTesseract_MapsCommonCodes(string iso, string expected) =>
        Assert.Equal(expected, DvdSubtitleOcr.MapIsoLanguageToTesseract(iso));

    [Fact]
    public void Mpeg2TimestampUnwrappingStream_UnwrapsCellPtsResetAcrossPacks()
    {
        static byte[] BuildPack(long scrTicks, long ptsTicks)
        {
            var pack = new byte[2048];
            pack[2] = 0x01; pack[3] = 0xBA;
            pack[4] = 0x44; pack[6] = 0x04; pack[8] = 0x04;
            Mpeg2TimestampUnwrappingStream.EncodeScr(pack, 4, scrTicks);

            pack[16] = 0x01; pack[17] = 0xBD; pack[19] = 0x10;
            pack[20] = 0x80; pack[21] = 0x80; pack[22] = 0x05; pack[23] = 0x21;
            Mpeg2TimestampUnwrappingStream.EncodePts(pack, 23, ptsTicks);
            return pack;
        }

        long pack1Scr = 90_000L * 600;
        long pack1Pts = pack1Scr + 45_000;
        long pack2Pts = 18_000;

        byte[] raw = new byte[4096];
        Buffer.BlockCopy(BuildPack(pack1Scr, pack1Pts), 0, raw, 0, 2048);
        Buffer.BlockCopy(BuildPack(0, pack2Pts), 0, raw, 2048, 2048);

        using var unwrapper = new Mpeg2TimestampUnwrappingStream(new MemoryStream(raw));
        byte[] output = new byte[4096];
        int total = 0;
        while (total < output.Length && unwrapper.Read(output, total, output.Length - total) is > 0 and int n)
            total += n;

        Assert.Equal(4096, total);
        Assert.Equal(pack1Pts, Mpeg2TimestampUnwrappingStream.DecodePts(output, 23));
        Assert.Equal(pack1Scr + 3600 + pack2Pts, Mpeg2TimestampUnwrappingStream.DecodePts(output, 2048 + 23));
    }

    [Fact]
    public void Mpeg2TimestampUnwrappingStream_Seek_PreservesPackAlignment()
    {
        byte[] raw = new byte[4096];
        raw[2] = 0x01; raw[3] = 0xBA;
        raw[2048 + 2] = 0x01; raw[2048 + 3] = 0xBA;
        raw[2048 + 100] = 0xAB;
        raw[2048 + 101] = 0xCD;

        using var unwrapper = new Mpeg2TimestampUnwrappingStream(new MemoryStream(raw));
        long pos = unwrapper.Seek(2048 + 100, SeekOrigin.Begin);
        Assert.Equal(2048 + 100, pos);

        byte[] two = new byte[2];
        int read = unwrapper.Read(two, 0, 2);
        Assert.Equal(2, read);
        Assert.Equal(new byte[] { 0xAB, 0xCD }, two);
    }

    [Fact]
    public void SelectMpegSubtitleStreamId_PrefersLanguageAndExcludesFailedId()
    {
        var mpegInfo = new DvdVideoInfo(
            TimeSpan.FromMinutes(100),
            720,
            576,
            [new DvdAudioTrack(0, 0, "ac3", 6, "cze", null, 0x80)],
            [
                new DvdSubtitleTrack(1, 0, "dvd_subtitle", "eng", 0x20),
                new DvdSubtitleTrack(2, 1, "dvd_subtitle", "cze", 0x22)
            ]);

        var selected = new DvdSubtitleTrack(2, 1, "dvd_subtitle", "cze", 0x21);
        Assert.Equal(0x22, DvdVideoConverter.SelectMpegSubtitleStreamId(mpegInfo, selected, excludeStreamId: 0x21));
        Assert.Null(DvdVideoConverter.SelectMpegSubtitleStreamId(mpegInfo, selected, excludeStreamId: 0x21, allowedStreamIds: [0x20]));
    }

    [Fact]
    public void PreflightOcr_ThrowsImmediatelyWhenLanguageMissing()
    {
        using var tmp = new TempDirectory();
        var ex = Assert.Throws<InvalidOperationException>(() =>
            DvdSubtitleOcr.PreflightOcr("nonexistent_lang_xyz", tmp.Path));
        Assert.Contains("nonexistent_lang_xyz.traineddata", ex.Message);
    }
}
