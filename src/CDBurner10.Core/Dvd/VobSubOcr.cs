using System.Globalization;
using System.Text;
using Nikse.SubtitleEdit.Core.VobSub;
using SkiaSharp;
using TesseractOCR;
using TesseractOCR.Enums;
using TessImage = TesseractOCR.Pix.Image;

namespace CDBurner10.Core.Dvd;

internal sealed record VobSubOcrCue(TimeSpan Start, TimeSpan End, string ImagePath);

internal interface IVobSubTextRecognizer : IDisposable
{
    string Recognize(string imagePath);
}

internal static class VobSubOcr
{
    internal static string GenerateSrt(
        string mpegProgramStreamPath,
        string workspacePath,
        int streamId,
        bool isPal,
        string? tessdataPath,
        string language,
        IProgress<DvdMp4Progress>? progress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(workspacePath);

        List<VobSubMergedPack> packs;
        using (var stream = new FileStream(mpegProgramStreamPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var parser = new VobSubParser(isPal);
            parser.Open(stream);
            packs = parser.MergeVobSubPacks()
                .Where(pack => pack.StreamId == streamId)
                .OrderBy(pack => pack.StartTime)
                .ToList();
        }

        if (packs.Count == 0)
            throw new InvalidOperationException(
                $"The selected DVD subtitle stream (SPU id 0x{streamId:X2}) was not present in the extracted MPEG stream.");

        var cues = new List<VobSubOcrCue>(packs.Count);
        for (int i = 0; i < packs.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using SKBitmap? bitmap = packs[i].GetBitmap();
            if (bitmap is not null && bitmap.Width > 0 && bitmap.Height > 0)
            {
                string imagePath = Path.Combine(workspacePath, $"subtitle_{i + 1:D5}.png");
                SavePreprocessedPng(bitmap, imagePath);
                cues.Add(new VobSubOcrCue(packs[i].StartTime, packs[i].EndTime, imagePath));
            }

            int extractionPercent = 20 + (int)Math.Round((i + 1) * 5.0 / packs.Count);
            progress?.Report(new DvdMp4Progress(
                extractionPercent,
                0,
                0,
                TimeSpan.Zero,
                $"Extracting DVD subtitle bitmaps... {i + 1}/{packs.Count}"));
        }

        if (cues.Count == 0)
            throw new InvalidOperationException("The selected DVD subtitle stream contained no decodable bitmap events.");

        using var recognizer = new TesseractTextRecognizer(tessdataPath, language);
        string srt = CreateSrt(cues, recognizer, cancellationToken, (done, total) =>
        {
            int percent = 25 + (int)Math.Round(done * 15.0 / Math.Max(1, total));
            progress?.Report(new DvdMp4Progress(
                percent,
                0,
                0,
                TimeSpan.Zero,
                $"Recognizing DVD subtitles... {done}/{total}"));
        });

        cancellationToken.ThrowIfCancellationRequested();
        string srtPath = Path.Combine(workspacePath, "subtitles.srt");
        File.WriteAllText(srtPath, srt, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return srtPath;
    }

    internal static string CreateSrt(
        IEnumerable<VobSubOcrCue> cues,
        IVobSubTextRecognizer recognizer,
        CancellationToken cancellationToken = default,
        Action<int, int>? progress = null)
    {
        var ordered = cues.OrderBy(cue => cue.Start).ToList();
        var recognized = new List<(TimeSpan Start, TimeSpan End, string Text)>();
        for (int i = 0; i < ordered.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cue = ordered[i];
            string text = NormalizeRecognizedText(recognizer.Recognize(cue.ImagePath));
            if (cue.End > cue.Start && text.Length > 0)
                recognized.Add((cue.Start < TimeSpan.Zero ? TimeSpan.Zero : cue.Start, cue.End, text));
            progress?.Invoke(i + 1, ordered.Count);
        }

        if (recognized.Count == 0)
            throw new InvalidOperationException(
                "OCR did not recognize any usable text in the selected DVD subtitle stream. Try another language pack or subtitle track.");

        var output = new StringBuilder();
        for (int i = 0; i < recognized.Count; i++)
        {
            var cue = recognized[i];
            output.Append(i + 1).Append("\r\n")
                .Append(FormatSrtTimestamp(cue.Start)).Append(" --> ")
                .Append(FormatSrtTimestamp(cue.End)).Append("\r\n")
                .Append(cue.Text).Append("\r\n\r\n");
        }

        return output.ToString();
    }

    internal static string FormatSrtTimestamp(TimeSpan timestamp)
    {
        if (timestamp < TimeSpan.Zero)
            timestamp = TimeSpan.Zero;

        long totalHours = (long)timestamp.TotalHours;
        return string.Create(CultureInfo.InvariantCulture,
            $"{totalHours:00}:{timestamp.Minutes:00}:{timestamp.Seconds:00},{timestamp.Milliseconds:000}");
    }

    private static string NormalizeRecognizedText(string? text) =>
        string.Join("\n", (text ?? string.Empty)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0));

    private static void SavePreprocessedPng(SKBitmap bitmap, string path)
    {
        int width = Math.Max(1, bitmap.Width * 3);
        int height = Math.Max(1, bitmap.Height * 3);
        float contrast = 1.6f;
        float offset = 128 * (1 - contrast);
        using var grayscaleContrast = SKColorFilter.CreateColorMatrix(
        [
            0.2126f * contrast, 0.7152f * contrast, 0.0722f * contrast, 0, offset,
            0.2126f * contrast, 0.7152f * contrast, 0.0722f * contrast, 0, offset,
            0.2126f * contrast, 0.7152f * contrast, 0.0722f * contrast, 0, offset,
            0, 0, 0, 1, 0
        ]);
        using var paint = new SKPaint
        {
            IsAntialias = true,
            ColorFilter = grayscaleContrast
        };
        using var sourceImage = SKImage.FromBitmap(bitmap);
        using var processed = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using (var canvas = new SKCanvas(processed))
        {
            canvas.Clear(SKColors.Black);
            canvas.DrawImage(
                sourceImage,
                new SKRect(0, 0, bitmap.Width, bitmap.Height),
                new SKRect(0, 0, width, height),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear),
                paint);
        }

        using SKData encoded = processed.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("Could not encode a preprocessed DVD subtitle bitmap as PNG.");
        File.WriteAllBytes(path, encoded.ToArray());
    }

    private sealed class TesseractTextRecognizer : IVobSubTextRecognizer
    {
        private readonly Engine _engine;

        public TesseractTextRecognizer(string? configuredPath, string language)
        {
            if (string.IsNullOrWhiteSpace(language) ||
                language.Split('+').Any(code => code.Length == 0 || code.Any(ch => !char.IsLetterOrDigit(ch) && ch != '_')))
                throw new InvalidOperationException($"Invalid Tesseract language code '{language}'.");

            string dataPath = string.IsNullOrWhiteSpace(configuredPath)
                ? Path.Combine(AppContext.BaseDirectory, "tessdata")
                : Path.GetFullPath(configuredPath);
            if (!Directory.Exists(dataPath))
                throw new InvalidOperationException(
                    $"Tesseract language data directory was not found: '{dataPath}'. Install the bundled English model or choose a tessdata folder in Settings.");

            foreach (string code in language.Split('+'))
            {
                if (!File.Exists(Path.Combine(dataPath, $"{code}.traineddata")))
                    throw new InvalidOperationException(
                        $"Tesseract language data '{code}.traineddata' was not found in '{dataPath}'. Add that model or choose another OCR language in Settings.");
            }

            try
            {
                _engine = new Engine(dataPath, language, EngineMode.LstmOnly);
            }
            catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or
                                       TypeInitializationException or TesseractOCR.Exceptions.TesseractException)
            {
                throw new InvalidOperationException(
                    $"Could not initialize Tesseract OCR for language '{language}'. Verify the 64-bit native OCR files and install the Microsoft Visual C++ 2026 x64 Redistributable if needed.",
                    ex);
            }
        }

        public string Recognize(string imagePath)
        {
            try
            {
                using TessImage image = TessImage.LoadFromFile(imagePath);
                using var page = _engine.Process(image, PageSegMode.SingleBlock);
                return page.Text;
            }
            catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or
                                       TypeInitializationException or TesseractOCR.Exceptions.TesseractException)
            {
                throw new InvalidOperationException(
                    $"Tesseract OCR failed while reading '{Path.GetFileName(imagePath)}'. Verify the selected language model and native OCR runtime.",
                    ex);
            }
        }

        public void Dispose() => _engine.Dispose();
    }
}
