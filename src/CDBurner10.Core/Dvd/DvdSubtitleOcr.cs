using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Text;
using Nikse.SubtitleEdit.Core.VobSub;
using SkiaSharp;
using TesseractOCR;
using TesseractOCR.Enums;

namespace CDBurner10.Core.Dvd;

public sealed record TessdataLanguageOption(string Code, string DisplayName);

internal sealed record OcrSubtitleCue(TimeSpan Start, TimeSpan End, string Text);

public static class DvdSubtitleOcr
{
    private const string TessdataFastBaseUrl = "https://github.com/tesseract-ocr/tessdata_fast/raw/main/";

    private static readonly HttpClient SharedHttpClient = new()
    {
        Timeout = TimeSpan.FromMinutes(3)
    };

    public static IReadOnlyList<TessdataLanguageOption> CommonLanguages { get; } =
    [
        new("eng", "English (eng)"),
        new("ces", "Czech (ces)"),
        new("slk", "Slovak (slk)"),
        new("deu", "German (deu)"),
        new("fra", "French (fra)"),
        new("spa", "Spanish (spa)"),
        new("ita", "Italian (ita)"),
        new("pol", "Polish (pol)"),
        new("por", "Portuguese (por)"),
        new("nld", "Dutch (nld)"),
        new("rus", "Russian (rus)"),
        new("ukr", "Ukrainian (ukr)"),
        new("hun", "Hungarian (hun)"),
        new("swe", "Swedish (swe)"),
        new("nor", "Norwegian (nor)"),
        new("dan", "Danish (dan)"),
        new("fin", "Finnish (fin)"),
        new("tur", "Turkish (tur)"),
        new("ell", "Greek (ell)"),
        new("jpn", "Japanese (jpn)"),
        new("kor", "Korean (kor)"),
        new("chi_sim", "Chinese Simplified (chi_sim)"),
        new("chi_tra", "Chinese Traditional (chi_tra)")
    ];

    public static string BundledTessdataDirectory =>
        Path.Combine(AppContext.BaseDirectory, "tessdata");

    public static string UserTessdataDirectory =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CDBurner10",
            "tessdata");

    public static string GetWritableTessdataDirectory(string? configuredTessdataPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredTessdataPath))
        {
            string trimmed = configuredTessdataPath.Trim();
            try
            {
                Directory.CreateDirectory(trimmed);
                return trimmed;
            }
            catch
            {
                // Fall back to user-writable AppData tessdata directory
            }
        }

        Directory.CreateDirectory(UserTessdataDirectory);
        return UserTessdataDirectory;
    }

    public static IReadOnlyList<string> GetInstalledLanguages(string? configuredTessdataPath = null)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string dir in GetSearchDirectories(configuredTessdataPath))
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir, "*.traineddata", SearchOption.TopDirectoryOnly))
                {
                    string code = Path.GetFileNameWithoutExtension(file);
                    if (!string.IsNullOrWhiteSpace(code) &&
                        !string.Equals(code, "osd", StringComparison.OrdinalIgnoreCase))
                    {
                        found.Add(code);
                    }
                }
            }
            catch
            {
                // Ignore unreadable directories
            }
        }

        return found.OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static string ResolveTessdataDirectory(string languageCode, string? configuredTessdataPath = null)
    {
        string normalizedLang = string.IsNullOrWhiteSpace(languageCode) ? "eng" : languageCode.Trim();
        string[] requiredLangs = normalizedLang.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (requiredLangs.Length == 0)
            requiredLangs = ["eng"];

        var checkedDirs = new List<string>();
        foreach (string dir in GetSearchDirectories(configuredTessdataPath))
        {
            checkedDirs.Add(dir);
            if (!Directory.Exists(dir)) continue;

            bool hasAll = requiredLangs.All(lang =>
                File.Exists(Path.Combine(dir, $"{lang}.traineddata")));
            if (hasAll)
                return dir;
        }

        string missingList = string.Join(", ", requiredLangs.Select(l => $"{l}.traineddata"));
        throw new InvalidOperationException(
            $"Tesseract language data ({missingList}) was not found. " +
            $"Checked: {string.Join("; ", checkedDirs)}. " +
            "Download the language pack in Settings / DVD-to-MP4 or select a tessdata folder containing it.");
    }

    public static async Task<string> DownloadLanguageAsync(
        string languageCode,
        string? configuredTessdataPath = null,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(languageCode))
            throw new ArgumentException("Language code cannot be empty.", nameof(languageCode));

        string lang = languageCode.Trim();
        string targetDir = GetWritableTessdataDirectory(configuredTessdataPath);
        string destPath = Path.Combine(targetDir, $"{lang}.traineddata");
        string tempPath = destPath + $".{Guid.NewGuid():N}.tmp";
        string url = $"{TessdataFastBaseUrl}{Uri.EscapeDataString(lang)}.traineddata";

        try
        {
            using var response = await SharedHttpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"Failed to download '{lang}.traineddata' (HTTP {(int)response.StatusCode} {response.ReasonPhrase}).");
            }

            long? totalBytes = response.Content.Headers.ContentLength;
            await using (var contentStream = await response.Content.ReadAsStreamAsync(ct))
            await using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                byte[] buffer = new byte[81920];
                long downloaded = 0;
                int read;
                while ((read = await contentStream.ReadAsync(buffer, ct)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                    downloaded += read;
                    if (totalBytes is > 0)
                        progress?.Report(Math.Clamp((double)downloaded / totalBytes.Value * 100.0, 0, 100));
                }
            }

            File.Move(tempPath, destPath, overwrite: true);
            progress?.Report(100);
            return destPath;
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch
            {
                // Best-effort cleanup
            }
            throw;
        }
    }

    public static string MapIsoLanguageToTesseract(string? isoLanguage)
    {
        if (string.IsNullOrWhiteSpace(isoLanguage))
            return "eng";

        string code = isoLanguage.Trim().ToLowerInvariant();
        return code switch
        {
            "en" or "eng" => "eng",
            "cs" or "ces" or "cze" => "ces",
            "sk" or "slk" or "slo" => "slk",
            "de" or "deu" or "ger" => "deu",
            "fr" or "fra" or "fre" => "fra",
            "es" or "spa" => "spa",
            "it" or "ita" => "ita",
            "pl" or "pol" => "pol",
            "pt" or "por" => "por",
            "nl" or "nld" or "dut" => "nld",
            "ru" or "rus" => "rus",
            "uk" or "ukr" => "ukr",
            "hu" or "hun" => "hun",
            "sv" or "swe" => "swe",
            "no" or "nor" or "nob" or "nno" => "nor",
            "da" or "dan" => "dan",
            "fi" or "fin" => "fin",
            "tr" or "tur" => "tur",
            "el" or "ell" or "gre" => "ell",
            "ja" or "jpn" => "jpn",
            "ko" or "kor" => "kor",
            "zh" or "zho" or "chi" => "chi_sim",
            _ => code.Length == 3 ? code : "eng"
        };
    }

    internal static int? ParseFfprobeStreamId(string? rawId)
    {
        if (string.IsNullOrWhiteSpace(rawId))
            return null;

        string trimmed = rawId.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return int.TryParse(trimmed[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int hexId)
                ? hexId
                : null;
        }

        return int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int decId)
            ? decId
            : null;
    }

    internal static void PreflightOcr(string languageCode, string? configuredTessdataPath)
    {
        string tessdataDir = ResolveTessdataDirectory(languageCode, configuredTessdataPath);
        string lang = string.IsNullOrWhiteSpace(languageCode) ? "eng" : languageCode.Trim();
        using Engine engine = CreateEngine(tessdataDir, lang);
    }

    internal static async Task<string> ExtractAndOcrToSrtAsync(
        string mpegPath,
        int targetStreamId,
        string outputSrtPath,
        string languageCode,
        string? configuredTessdataPath,
        IProgress<(int Current, int Total, TimeSpan Remaining)>? progress = null,
        CancellationToken ct = default,
        Func<IReadOnlyList<int>, Task<int?>>? resolveAlternateStreamId = null)
    {
        if (!File.Exists(mpegPath))
            throw new FileNotFoundException("MPEG stream for subtitle OCR was not found.", mpegPath);

        string tessdataDir = ResolveTessdataDirectory(languageCode, configuredTessdataPath);
        string lang = string.IsNullOrWhiteSpace(languageCode) ? "eng" : languageCode.Trim();

        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            var parser = new VobSubParser(isPal: true);
            using (var fs = new FileStream(mpegPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var unwrapped = new Mpeg2TimestampUnwrappingStream(fs))
            {
                parser.Open(unwrapped);
            }

            ct.ThrowIfCancellationRequested();

            List<VobSubMergedPack> allPacks = parser.MergeVobSubPacks();
            int effectiveStreamId = targetStreamId;
            var matchingPacks = allPacks
                .Where(p => p.StreamId == effectiveStreamId)
                .ToList();

            var availableStreamIds = allPacks
                .Select(p => p.StreamId)
                .Distinct()
                .OrderBy(id => id)
                .ToList();

            if (matchingPacks.Count == 0 && resolveAlternateStreamId is not null && availableStreamIds.Count > 0)
            {
                int? alternateId = resolveAlternateStreamId(availableStreamIds).GetAwaiter().GetResult();
                if (alternateId is int resolvedId && resolvedId != effectiveStreamId)
                {
                    effectiveStreamId = resolvedId;
                    matchingPacks = allPacks
                        .Where(p => p.StreamId == effectiveStreamId)
                        .ToList();
                }
            }

            if (matchingPacks.Count == 0)
            {
                var availableIds = availableStreamIds
                    .Select(id => $"0x{id:X2}")
                    .ToList();

                string detail = availableIds.Count > 0
                    ? $"found: {string.Join(", ", availableIds)}"
                    : "no DVD subtitle packets found";

                throw new InvalidOperationException(
                    $"Selected DVD subtitle stream (StreamId 0x{targetStreamId:X2}) was not found in the MPEG stream ({detail}).");
            }

            VobSubParser.FixPackTimes(matchingPacks);

            using Engine engine = CreateEngine(tessdataDir, lang);
            var cues = new List<OcrSubtitleCue>(matchingPacks.Count);
            var ocrSw = Stopwatch.StartNew();

            for (int i = 0; i < matchingPacks.Count; i++)
            {
                ct.ThrowIfCancellationRequested();

                var pack = matchingPacks[i];
                using SKBitmap? bitmap = pack.GetBitmap();
                if (bitmap is not null && bitmap.Width > 0 && bitmap.Height > 0)
                {
                    byte[] pngBytes = PreprocessBitmapToPng(bitmap);
                    using var pix = TesseractOCR.Pix.Image.LoadFromMemory(pngBytes);
                    using var page = engine.Process(pix, PageSegMode.Auto);
                    string text = NormalizeOcrText(page.Text);

                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        TimeSpan start = pack.StartTime < TimeSpan.Zero ? TimeSpan.Zero : pack.StartTime;
                        TimeSpan end = pack.EndTime > start ? pack.EndTime : start + TimeSpan.FromSeconds(2);
                        cues.Add(new OcrSubtitleCue(start, end, text));
                    }
                }

                TimeSpan remaining = TimeSpan.Zero;
                int done = i + 1;
                if (done >= 5 && ocrSw.Elapsed >= TimeSpan.FromSeconds(1))
                {
                    double secsPerCue = ocrSw.Elapsed.TotalSeconds / done;
                    remaining = TimeSpan.FromSeconds(secsPerCue * (matchingPacks.Count - done));
                }

                progress?.Report((done, matchingPacks.Count, remaining));
            }

            if (cues.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Subtitle OCR produced no usable text cues for DVD subtitle stream 0x{effectiveStreamId:X2} using language '{lang}'.");
            }

            string srtContent = BuildSrtContent(cues);
            string? dir = Path.GetDirectoryName(outputSrtPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllText(outputSrtPath, srtContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return outputSrtPath;
        }, ct);
    }

    private static Engine CreateEngine(string tessdataDir, string languageCode)
    {
        try
        {
            return new Engine(tessdataDir, languageCode, EngineMode.Default);
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or TypeInitializationException)
        {
            throw new InvalidOperationException(
                $"Tesseract native OCR runtime could not be loaded: {ex.Message}", ex);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Failed to initialize Tesseract OCR for language '{languageCode}' in '{tessdataDir}': {ex.Message}", ex);
        }
    }

    internal static byte[] PreprocessBitmapToPng(SKBitmap source)
    {
        // Analyze opaque pixels to detect light-on-dark/transparent vs dark-on-light glyphs.
        long lumSum = 0;
        long opaqueCount = 0;
        for (int y = 0; y < source.Height; y++)
        {
            for (int x = 0; x < source.Width; x++)
            {
                SKColor c = source.GetPixel(x, y);
                if (c.Alpha > 128)
                {
                    lumSum += (c.Red * 299 + c.Green * 587 + c.Blue * 114) / 1000;
                    opaqueCount++;
                }
            }
        }

        bool lightText = opaqueCount == 0 || (lumSum / opaqueCount) >= 96;
        SKColor flattenBg = lightText ? SKColors.Black : SKColors.White;

        // 1. Flatten transparent background onto solid color.
        using var flattened = new SKBitmap(source.Width, source.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using (var canvas = new SKCanvas(flattened))
        using (var srcImage = SKImage.FromBitmap(source))
        {
            canvas.Clear(flattenBg);
            canvas.DrawImage(srcImage, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest));
        }

        // 2. Upscale 3x for LSTM accuracy on small DVD subtitle glyphs.
        const int scale = 3;
        int scaledW = flattened.Width * scale;
        int scaledH = flattened.Height * scale;
        using var upscaled = flattened.Resize(
            new SKImageInfo(scaledW, scaledH, SKColorType.Bgra8888, SKAlphaType.Opaque),
            new SKSamplingOptions(SKCubicResampler.Mitchell));

        SKBitmap working = upscaled ?? flattened;

        // 3. Grayscale + contrast stretch + invert (when lightText) onto padded white canvas.
        const int pad = 20;
        int outW = working.Width + pad * 2;
        int outH = working.Height + pad * 2;
        using var output = new SKBitmap(outW, outH, SKColorType.Bgra8888, SKAlphaType.Opaque);
        output.Erase(SKColors.White);

        for (int y = 0; y < working.Height; y++)
        {
            for (int x = 0; x < working.Width; x++)
            {
                SKColor c = working.GetPixel(x, y);
                int lum = (c.Red * 299 + c.Green * 587 + c.Blue * 114) / 1000;
                if (lightText)
                    lum = 255 - lum;

                // Contrast stretch around midpoint to sharpen glyph edges
                int stretched = Math.Clamp((int)((lum - 128) * 1.6 + 128), 0, 255);
                byte v = (byte)stretched;
                output.SetPixel(x + pad, y + pad, new SKColor(v, v, v, 255));
            }
        }

        using var image = SKImage.FromBitmap(output);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    internal static string NormalizeOcrText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var lines = raw
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrEmpty(l));

        return string.Join(Environment.NewLine, lines);
    }

    internal static string BuildSrtContent(IReadOnlyList<OcrSubtitleCue> cues)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < cues.Count; i++)
        {
            var cue = cues[i];
            sb.Append(i + 1).AppendLine();
            sb.Append(FormatSrtTimestamp(cue.Start))
              .Append(" --> ")
              .Append(FormatSrtTimestamp(cue.End))
              .AppendLine();
            sb.AppendLine(cue.Text);
            sb.AppendLine();
        }
        return sb.ToString();
    }

    internal static string FormatSrtTimestamp(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero) ts = TimeSpan.Zero;
        int totalHours = (int)ts.TotalHours;
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0:00}:{1:00}:{2:00},{3:000}",
            totalHours, ts.Minutes, ts.Seconds, ts.Milliseconds);
    }

    private static IEnumerable<string> GetSearchDirectories(string? configuredTessdataPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredTessdataPath))
            yield return configuredTessdataPath.Trim();

        yield return UserTessdataDirectory;
        yield return BundledTessdataDirectory;
    }
}

/// <summary>
/// Wraps a DVD MPEG-2 Program Stream (2048-byte packs) and unwraps SCR/PTS/DTS
/// discontinuities across DVD cell/VOB boundaries so VobSubParser sees a monotonic timeline.
/// </summary>
internal sealed class Mpeg2TimestampUnwrappingStream : Stream
{
    private const int PackSize = 2048;
    private const long PtsMask33 = 0x1_FFFF_FFFFL;
    private const long BackwardResetThreshold = 90_000L;       // 1s @ 90kHz
    private const long ForwardJumpThreshold = 90_000L * 30;    // 30s @ 90kHz
    private const long ContinuityStep = 3600L;                 // 40ms @ 90kHz

    private readonly Stream _inner;
    private readonly byte[] _packBuf = new byte[PackSize];
    private int _packPos;
    private int _packLen;
    private bool _hasLastScr;
    private long _lastScr;
    private long _scrOffset;

    public Mpeg2TimestampUnwrappingStream(Stream inner)
    {
        _inner = inner;
    }

    public override bool CanRead => true;
    public override bool CanSeek => _inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => _inner.Length;

    public override long Position
    {
        get => _inner.Position - (_packLen - _packPos);
        set => Seek(value, SeekOrigin.Begin);
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        int totalRead = 0;
        while (totalRead < count)
        {
            if (_packPos >= _packLen)
            {
                if (!FillNextPack())
                    break;
            }

            int available = _packLen - _packPos;
            int toCopy = Math.Min(available, count - totalRead);
            Buffer.BlockCopy(_packBuf, _packPos, buffer, offset + totalRead, toCopy);
            _packPos += toCopy;
            totalRead += toCopy;
        }

        return totalRead;
    }

    private bool FillNextPack()
    {
        _packPos = 0;
        _packLen = 0;
        while (_packLen < PackSize)
        {
            int n = _inner.Read(_packBuf, _packLen, PackSize - _packLen);
            if (n <= 0) break;
            _packLen += n;
        }

        if (_packLen == 0)
            return false;

        if (_packLen == PackSize &&
            _packBuf[0] == 0x00 && _packBuf[1] == 0x00 && _packBuf[2] == 0x01 && _packBuf[3] == 0xBA)
        {
            ProcessMpeg2Pack(_packBuf);
        }

        return true;
    }

    private void ProcessMpeg2Pack(byte[] buf)
    {
        if ((buf[4] & 0xC4) != 0x44)
            return;

        long scr = DecodeScr(buf, 4);
        if (_hasLastScr)
        {
            if (scr < _lastScr - BackwardResetThreshold || scr > _lastScr + ForwardJumpThreshold)
            {
                _scrOffset += _lastScr - scr + ContinuityStep;
            }
        }
        _lastScr = scr;
        _hasLastScr = true;

        if (_scrOffset == 0)
            return;

        EncodeScr(buf, 4, (scr + _scrOffset) & PtsMask33);

        int stuffing = buf[13] & 0x07;
        int p = 14 + stuffing;
        while (p + 9 <= PackSize &&
               buf[p] == 0x00 && buf[p + 1] == 0x00 && buf[p + 2] == 0x01)
        {
            byte streamId = buf[p + 3];
            int pesLen = (buf[p + 4] << 8) | buf[p + 5];

            // Video/Audio/PrivateStream1 PES packets (skip system/padding/program_stream_map)
            if (streamId >= 0xBD && streamId != 0xBE && streamId != 0xBF && streamId != 0xF0 && streamId != 0xF1)
            {
                int ptsDtsFlags = (buf[p + 7] >> 6) & 0x03;
                int hdrDataLen = buf[p + 8];
                if (ptsDtsFlags >= 2 && hdrDataLen >= 5 && p + 14 <= PackSize)
                {
                    long pts = DecodePts(buf, p + 9);
                    EncodePts(buf, p + 9, (pts + _scrOffset) & PtsMask33);
                }
                if (ptsDtsFlags == 3 && hdrDataLen >= 10 && p + 19 <= PackSize)
                {
                    long dts = DecodePts(buf, p + 14);
                    EncodePts(buf, p + 14, (dts + _scrOffset) & PtsMask33);
                }
            }

            if (pesLen == 0) break;
            p += 6 + pesLen;
        }
    }

    internal static long DecodeScr(byte[] buf, int o) =>
        (((long)(buf[o] & 0x38)) << 27)
        | (((long)(buf[o] & 0x03)) << 28)
        | ((long)buf[o + 1] << 20)
        | (((long)(buf[o + 2] & 0xF8)) << 12)
        | (((long)(buf[o + 2] & 0x03)) << 13)
        | ((long)buf[o + 3] << 5)
        | (long)((uint)(buf[o + 4] & 0xF8) >> 3);

    internal static void EncodeScr(byte[] buf, int o, long scr)
    {
        buf[o] = (byte)(0x44 | ((scr >> 27) & 0x38) | ((scr >> 28) & 0x03));
        buf[o + 1] = (byte)((scr >> 20) & 0xFF);
        buf[o + 2] = (byte)(0x04 | ((scr >> 12) & 0xF8) | ((scr >> 13) & 0x03));
        buf[o + 3] = (byte)((scr >> 5) & 0xFF);
        buf[o + 4] = (byte)((uint)(buf[o + 4] & 0x07) | (uint)((scr << 3) & 0xF8));
    }

    internal static long DecodePts(byte[] buf, int o) =>
        (((long)(buf[o] & 0x0E)) << 29)
        | ((long)buf[o + 1] << 22)
        | (((long)(buf[o + 2] & 0xFE)) << 14)
        | ((long)buf[o + 3] << 7)
        | ((long)(buf[o + 4] >> 1));

    internal static void EncodePts(byte[] buf, int o, long pts)
    {
        byte topNibble = (byte)(buf[o] & 0xF0);
        buf[o] = (byte)(topNibble | ((pts >> 29) & 0x0E) | 0x01);
        buf[o + 1] = (byte)((pts >> 22) & 0xFF);
        buf[o + 2] = (byte)(((pts >> 14) & 0xFE) | 0x01);
        buf[o + 3] = (byte)((pts >> 7) & 0xFF);
        buf[o + 4] = (byte)(((pts << 1) & 0xFE) | 0x01);
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long targetPos = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => Position + offset,
            SeekOrigin.End => Length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        if (targetPos < 0)
            targetPos = 0;

        _packPos = 0;
        _packLen = 0;
        if (targetPos == 0)
        {
            _hasLastScr = false;
            _lastScr = 0;
            _scrOffset = 0;
            return _inner.Seek(0, SeekOrigin.Begin);
        }

        long packStart = (targetPos / PackSize) * PackSize;
        int inPackOffset = (int)(targetPos - packStart);
        _inner.Seek(packStart, SeekOrigin.Begin);
        if (inPackOffset > 0 && FillNextPack())
            _packPos = Math.Min(inPackOffset, _packLen);

        return Position;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
