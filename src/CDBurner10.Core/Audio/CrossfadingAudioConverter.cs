using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using CDBurner10.Core.Dvd;
using CDBurner10.Core.Settings;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace CDBurner10.Core.Audio;

/// <summary>
/// Converts audio files (and CD-DA tracks) into 44.1 kHz 16-bit stereo PCM WAV files
/// with optional ReplayGain, pre/post-gap silence, CUE splitting, and linear crossfading
/// between consecutive tracks — powered by NAudio, FFmpeg, and Win32 CD-DA IOCTLs
/// (replaces closed-source BASS / bassmix).
/// </summary>
public sealed class CrossfadingAudioConverter : IDisposable
{
    private const int BytesPerSample = 2;
    private const int Channels = 2;
    private const int BytesPerFrame = BytesPerSample * Channels; // 4 bytes per stereo 16-bit frame
    private const int CdSectorBytes = 2352;
    internal const int MaxInitialMemoryStreamCapacity = 64 * 1024 * 1024; // 64 MiB cap on eager pre-allocation
    internal const double MinReplayGainDb = -24.0;
    internal const double MaxReplayGainDb = 24.0;

    private int _trackIndex;
    private string _nextTrackFileName = string.Empty;
    private short[]? _cachedNextSamples;
    private short[]? _pendingCrossfadeTail;
    private int _nextStartSampleOffset;

    public ReplayGainMode ProcessReplayGain { get; set; } = ReplayGainMode.None;
    public string[] Items { get; set; } = [];
    public TimeSpan CrossfadeLength { get; set; } = TimeSpan.Zero;
    public int TargetSampleRate { get; set; } = 44100;
    public string? TempDirectory { get; set; }

    public string NextToWav(IProgress<double>? progress = null, CancellationToken ct = default)
    {
        string fileName = Items[_trackIndex];
        _nextTrackFileName = _trackIndex >= Items.Length - 1 ? string.Empty : Items[_trackIndex + 1];
        _trackIndex++;
        var outputs = ToWav(fileName, null, 0f, 0f, progress, ct);
        return outputs[0];
    }

    public string ToWav(
        string fileName,
        float secondsPreGap = 0f,
        float secondsPostGap = 0f,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        var outputs = ToWav(fileName, null, secondsPreGap, secondsPostGap, progress, ct);
        return outputs[0];
    }

    public string[] ToWav(
        string fileName,
        double[]? splitPositions,
        float secondsPreGap,
        float secondsPostGap,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        BassAudioEngine.Initialize();
        if (TargetSampleRate <= 0)
            TargetSampleRate = 44100;

        progress?.Report(0);

        // Decode current track (or reuse pre-decoded next track from previous crossfade)
        short[] currentSamples;
        int startSampleOffset;
        if (_cachedNextSamples is not null)
        {
            currentSamples = _cachedNextSamples;
            startSampleOffset = _nextStartSampleOffset;
            _cachedNextSamples = null;
            _nextStartSampleOffset = 0;
        }
        else
        {
            currentSamples = DecodeToStereo16Pcm(fileName, ct);
            ApplyReplayGainIfEnabled(fileName, currentSamples);
            startSampleOffset = 0;
        }

        // Handle CUE splitting (no crossfading when splitting a single file)
        if (splitPositions is { Length: > 0 })
        {
            var splitResults = WriteSplitFiles(fileName, currentSamples, splitPositions, secondsPreGap, secondsPostGap, progress, ct);
            progress?.Report(100);
            return splitResults;
        }

        short[]? crossfadeFirstHalf = null;
        int endSampleExclusive = currentSamples.Length;

        // Prepare crossfade overlap with the upcoming track if configured
        if (CrossfadeLength > TimeSpan.Zero && !string.IsNullOrEmpty(_nextTrackFileName))
        {
            var nextSamples = DecodeToStereo16Pcm(_nextTrackFileName, ct);
            ApplyReplayGainIfEnabled(_nextTrackFileName, nextSamples);

            int currentRemainingFrames = Math.Max(0, (currentSamples.Length - startSampleOffset) / Channels);
            int nextFrames = nextSamples.Length / Channels;
            int requestedFadeFrames = (int)(CrossfadeLength.TotalSeconds * TargetSampleRate);
            int fadeFrames = Math.Min(requestedFadeFrames, Math.Min(currentRemainingFrames / 2, nextFrames / 2));

            if (fadeFrames > 0)
            {
                int fadeSamples = fadeFrames * Channels;
                int fadeStartInCurrent = currentSamples.Length - fadeSamples;
                var mixedFade = new short[fadeSamples];

                for (int frame = 0; frame < fadeFrames; frame++)
                {
                    double t = (double)frame / fadeFrames;
                    double outGain = 1.0 - t;
                    double inGain = t;
                    int sIdx = frame * Channels;

                    for (int ch = 0; ch < Channels; ch++)
                    {
                        double mixed = currentSamples[fadeStartInCurrent + sIdx + ch] * outGain
                                     + nextSamples[sIdx + ch] * inGain;
                        mixedFade[sIdx + ch] = ClampToInt16(mixed);
                    }
                }

                int midFrames = fadeFrames / 2;
                int midSamples = midFrames * Channels;
                crossfadeFirstHalf = mixedFade[..midSamples];
                _pendingCrossfadeTail = mixedFade[midSamples..];
                _cachedNextSamples = nextSamples;
                _nextStartSampleOffset = fadeSamples;
                endSampleExclusive = fadeStartInCurrent;
            }
            else
            {
                _cachedNextSamples = nextSamples;
                _nextStartSampleOffset = 0;
            }
        }

        var results = new List<string>();
        WavWriter? writer = null;
        try
        {
            writer = CreateTempWriter(fileName, 1);
            WriteSilence(writer, secondsPreGap);

            // Prepend second half of previous crossfade if any
            if (_pendingCrossfadeTail is not null && startSampleOffset > 0)
            {
                WriteShortArrayChunked(writer, _pendingCrossfadeTail, 0, _pendingCrossfadeTail.Length, ct);
                _pendingCrossfadeTail = null;
            }

            // Write main body of current track
            int bodyLength = Math.Max(0, endSampleExclusive - startSampleOffset);
            WriteShortArrayChunked(writer, currentSamples, startSampleOffset, bodyLength, ct, progress,
                crossfadeFirstHalf is not null ? 90.0 : 100.0);

            // Append first half of outgoing crossfade
            if (crossfadeFirstHalf is not null)
            {
                WriteShortArrayChunked(writer, crossfadeFirstHalf, 0, crossfadeFirstHalf.Length, ct);
            }

            WriteSilenceAndClose(writer, secondsPostGap);
            results.Add(writer.FileName);
            writer = null;
        }
        finally
        {
            writer?.Dispose();
        }

        if (string.IsNullOrEmpty(_nextTrackFileName))
        {
            _cachedNextSamples = null;
            _pendingCrossfadeTail = null;
            _nextStartSampleOffset = 0;
        }

        progress?.Report(100);
        return results.ToArray();
    }

    private string[] WriteSplitFiles(
        string fileName,
        short[] samples,
        double[] splitPositions,
        float secondsPreGap,
        float secondsPostGap,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        var results = new List<string>();
        int totalFrames = samples.Length / Channels;
        var sorted = splitPositions
            .Where(double.IsFinite)
            .OrderBy(p => p)
            .ToArray();

        if (sorted.Length == 0)
            throw new ArgumentException("Split positions must contain at least one finite value.", nameof(splitPositions));

        try
        {
            for (int i = 0; i < sorted.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                int startFrame = (int)Math.Clamp(Math.Round(sorted[i] * TargetSampleRate), 0, totalFrames);
                int endFrame = i + 1 < sorted.Length
                    ? (int)Math.Clamp(Math.Round(sorted[i + 1] * TargetSampleRate), startFrame, totalFrames)
                    : totalFrames;

                int startSample = startFrame * Channels;
                int sampleCount = Math.Max(0, (endFrame - startFrame) * Channels);

                WavWriter? writer = null;
                try
                {
                    writer = CreateTempWriter(fileName, i + 1);
                    results.Add(writer.FileName);
                    WriteSilence(writer, secondsPreGap);
                    WriteShortArrayChunked(writer, samples, startSample, sampleCount, ct);
                    WriteSilenceAndClose(writer, secondsPostGap);
                    writer = null;
                }
                finally
                {
                    writer?.Dispose();
                }

                progress?.Report((i + 1) * 100.0 / sorted.Length);
            }

            return results.ToArray();
        }
        catch
        {
            foreach (var path in results)
            {
                Utilities.PathHelper.TryDeleteFile(path);
            }
            throw;
        }
    }

    private short[] DecodeToStereo16Pcm(string filePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // 1. MixedMode:driveIdx,trackIdx or .cda audio CD tracks -> Win32 IOCTL_CDROM_RAW_READ
        if (filePath.StartsWith("MixedMode:", StringComparison.OrdinalIgnoreCase))
        {
            var payload = filePath["MixedMode:".Length..];
            var parts = payload.Split(',');
            if (parts.Length == 2 &&
                int.TryParse(parts[0], out int driveIdx) &&
                int.TryParse(parts[1], out int trackIdx))
            {
                var letter = CdAudioDevice.GetDriveLetterByIndex(driveIdx)
                             ?? throw new InvalidOperationException($"CD drive index {driveIdx} not found.");
                using var ms = new MemoryStream();
                CdAudioDevice.ReadAudioTrackPcm(letter, trackIdx + 1, ms, ct: ct);
                return BytesToShorts(ms.ToArray());
            }
        }

        if (PlaylistParser.IsCda(filePath))
        {
            var root = Path.GetPathRoot(filePath);
            if (!string.IsNullOrWhiteSpace(root) && CdAudioDevice.TryReadCdaTrackNumber(filePath, out int trackNum))
            {
                using var ms = new MemoryStream();
                CdAudioDevice.ReadAudioTrackPcm(root, trackNum, ms, ct: ct);
                return BytesToShorts(ms.ToArray());
            }
        }

        if (!File.Exists(filePath))
            throw new FileNotFoundException($"Audio file not found: '{filePath}'", filePath);

        if (string.Equals(Path.GetExtension(filePath), ".m4p", StringComparison.OrdinalIgnoreCase))
            throw CreateUnsupportedWithoutFfmpegException(filePath);

        // 2. Fast path: already 16-bit stereo PCM WAV at TargetSampleRate
        if (filePath.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
        {
            bool limitExceeded = false;
            try
            {
                using var wav = new WaveFileReader(filePath);
                if (wav.WaveFormat.Encoding == WaveFormatEncoding.Pcm &&
                    wav.WaveFormat.SampleRate == TargetSampleRate &&
                    wav.WaveFormat.BitsPerSample == 16 &&
                    wav.WaveFormat.Channels == 2)
                {
                    long fileLength = new FileInfo(filePath).Length;
                    int initialCapacity = ComputeSafeInitialCapacity(wav.Length, fileLength);
                    using var ms = new MemoryStream(initialCapacity);
                    try
                    {
                        CopyToWithLimit(wav, ms, Array.MaxLength, filePath, ct);
                    }
                    catch (InvalidOperationException)
                    {
                        limitExceeded = true;
                        throw;
                    }
                    return BytesToShorts(ms.ToArray());
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (InvalidOperationException) when (limitExceeded)
            {
                throw;
            }
            catch
            {
                // Fall through to FFmpeg / NAudio
            }
        }

        // 3. FFmpeg decode (handles FLAC, MP3, OGG, Opus, WMA, WavPack, ALAC, APE, MPC, AAC, M4A, AIFF, etc.)
        string? ffmpeg = DvdVideoConverter.FindFfmpeg();
        if (!string.IsNullOrWhiteSpace(ffmpeg))
        {
            return DecodeViaFfmpeg(ffmpeg, filePath, TargetSampleRate, ct);
        }

        // 4. Pure NAudio fallback (WAV, MP3, WMA, M4A, AAC, AIFF via Windows Media Foundation)
        try
        {
            return DecodeViaNAudio(filePath, TargetSampleRate, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (NotSupportedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw CreateUnsupportedWithoutFfmpegException(filePath, ex);
        }
    }

    internal static NotSupportedException CreateUnsupportedWithoutFfmpegException(string filePath, Exception? inner = null)
    {
        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        var fileName = Path.GetFileName(filePath);
        if (ext == ".m4p")
        {
            return new NotSupportedException(
                $"Cannot decode '{fileName}': .m4p files are DRM-protected and cannot be converted.",
                inner);
        }

        if (ext is ".mp4" or ".m4v" or ".3gp")
        {
            return new NotSupportedException(
                $"Cannot decode '{fileName}': ffmpeg.exe is required to extract audio from {ext} files (or the file has no supported audio track). {DvdVideoConverter.InstallHint}",
                inner);
        }

        var label = string.IsNullOrEmpty(ext) ? "this format" : ext;
        return new NotSupportedException(
            $"Cannot decode '{fileName}': ffmpeg.exe is not installed and Windows could not decode {label} natively. {DvdVideoConverter.InstallHint}",
            inner);
    }

    private static short[] DecodeViaFfmpeg(string ffmpegPath, string filePath, int sampleRate, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-nostdin");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(filePath);
        psi.ArgumentList.Add("-vn");
        psi.ArgumentList.Add("-ar");
        psi.ArgumentList.Add(sampleRate.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-ac");
        psi.ArgumentList.Add("2");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("s16le");
        psi.ArgumentList.Add("pipe:1");

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start ffmpeg to decode '{filePath}'.");

        using var reg = ct.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        });

        try
        {
            using var ms = new MemoryStream();
            var errTask = process.StandardError.ReadToEndAsync(ct);
            CopyToWithLimit(process.StandardOutput.BaseStream, ms, Array.MaxLength, filePath, ct);
            process.WaitForExit();
            string stderr = errTask.GetAwaiter().GetResult();

            ct.ThrowIfCancellationRequested();

            if (process.ExitCode != 0)
                throw new InvalidOperationException(
                    $"Failed to decode audio file '{filePath}': {(string.IsNullOrWhiteSpace(stderr) ? $"ffmpeg exit {process.ExitCode}" : stderr.Trim())}");

            return BytesToShorts(ms.ToArray());
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(2_000);
                }
            }
            catch
            {
                // Best-effort cleanup if ffmpeg is still running or already exited
            }
        }
    }

    internal static int ComputeSafeInitialCapacity(long claimedLength, long actualStreamLength)
    {
        long safeUpper = Math.Max(0, actualStreamLength);
        long effective = Math.Clamp(claimedLength, 0, safeUpper);
        if (effective > Array.MaxLength)
        {
            throw new InvalidOperationException(
                $"Audio PCM length ({effective} bytes) exceeds safe in-memory buffer limit ({Array.MaxLength} bytes).");
        }
        return (int)Math.Min(effective, MaxInitialMemoryStreamCapacity);
    }

    private static void CopyToWithLimit(Stream source, MemoryStream destination, long maxBytes, string filePath, CancellationToken ct)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            total += read;
            if (total > maxBytes)
            {
                throw new InvalidOperationException(
                    $"Audio track '{Path.GetFileName(filePath)}' exceeds safe in-memory buffer limit ({maxBytes} bytes).");
            }
            destination.Write(buffer, 0, read);
        }
    }

    private static short[] DecodeViaNAudio(string filePath, int targetSampleRate, CancellationToken ct)
    {
        using var reader = new AudioFileReader(filePath);
        ISampleProvider provider = reader;

        if (provider.WaveFormat.Channels != Channels)
            provider = DownmixToStereo(provider);

        if (provider.WaveFormat.SampleRate != targetSampleRate)
            provider = new WdlResamplingSampleProvider(provider, targetSampleRate);

        var outSamples = new List<short>();
        int maxSamples = Array.MaxLength / BytesPerSample;
        var floatBuf = new float[targetSampleRate * Channels];
        int read;
        while ((read = provider.Read(floatBuf)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            if ((long)outSamples.Count + read > maxSamples)
            {
                throw new InvalidOperationException(
                    $"Audio track '{Path.GetFileName(filePath)}' exceeds safe in-memory buffer limit ({Array.MaxLength} bytes).");
            }
            for (int i = 0; i < read; i++)
            {
                outSamples.Add(ClampToInt16(floatBuf[i] * short.MaxValue));
            }
        }
        return outSamples.ToArray();
    }

    internal static ISampleProvider DownmixToStereo(ISampleProvider source)
    {
        int ch = source.WaveFormat.Channels;
        if (ch == Channels) return source;
        if (ch == 1) return new MonoToStereoSampleProvider(source);
        if (ch < 1) throw new ArgumentOutOfRangeException(nameof(source), "Audio source must have at least 1 channel.");
        return new MultichannelToStereoSampleProvider(source);
    }

    private sealed class MultichannelToStereoSampleProvider : ISampleProvider
    {
        private const float InvSqrt2 = 0.70710678f;
        private const float LfeGain = 0f; // ITU-R BS.775 excludes LFE from stereo downmix

        private readonly ISampleProvider _source;
        private readonly int _sourceChannels;
        private float[] _scratch = [];

        public WaveFormat WaveFormat { get; }

        public MultichannelToStereoSampleProvider(ISampleProvider source)
        {
            _source = source;
            _sourceChannels = source.WaveFormat.Channels;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, Channels);
        }

        public int Read(Span<float> buffer)
        {
            int framesRequested = buffer.Length / Channels;
            if (framesRequested <= 0) return 0;

            int sourceSamplesNeeded = framesRequested * _sourceChannels;
            if (_scratch.Length < sourceSamplesNeeded)
                _scratch = new float[sourceSamplesNeeded];

            int sourceRead = _source.Read(_scratch.AsSpan(0, sourceSamplesNeeded));
            int framesRead = sourceRead / _sourceChannels;

            for (int f = 0; f < framesRead; f++)
            {
                int srcIdx = f * _sourceChannels;
                MixFrame(_scratch, srcIdx, _sourceChannels, out float left, out float right);
                int dstIdx = f * Channels;
                buffer[dstIdx] = Math.Clamp(left, -1f, 1f);
                buffer[dstIdx + 1] = Math.Clamp(right, -1f, 1f);
            }

            return framesRead * Channels;
        }

        private static float Sanitize(float sample) => float.IsFinite(sample) ? sample : 0f;

        private static void MixFrame(float[] src, int idx, int channels, out float left, out float right)
        {
            float fl = Sanitize(src[idx]);
            float fr = Sanitize(src[idx + 1]);

            switch (channels)
            {
                case 3: // FL, FR, C
                {
                    float c = Sanitize(src[idx + 2]);
                    const float norm = 1f / (1f + InvSqrt2);
                    left = (fl + InvSqrt2 * c) * norm;
                    right = (fr + InvSqrt2 * c) * norm;
                    return;
                }
                case 4: // Quad: FL, FR, BL, BR
                {
                    float bl = Sanitize(src[idx + 2]);
                    float br = Sanitize(src[idx + 3]);
                    const float norm = 1f / (1f + InvSqrt2);
                    left = (fl + InvSqrt2 * bl) * norm;
                    right = (fr + InvSqrt2 * br) * norm;
                    return;
                }
                case 5: // 5.0: FL, FR, C, BL, BR
                {
                    float c = Sanitize(src[idx + 2]);
                    float bl = Sanitize(src[idx + 3]);
                    float br = Sanitize(src[idx + 4]);
                    const float norm = 1f / (1f + InvSqrt2 + InvSqrt2);
                    left = (fl + InvSqrt2 * c + InvSqrt2 * bl) * norm;
                    right = (fr + InvSqrt2 * c + InvSqrt2 * br) * norm;
                    return;
                }
                case 6: // 5.1: FL, FR, C, LFE, BL/SL, BR/SR
                {
                    float c = Sanitize(src[idx + 2]);
                    float lfe = Sanitize(src[idx + 3]);
                    float bl = Sanitize(src[idx + 4]);
                    float br = Sanitize(src[idx + 5]);
                    const float norm = 1f / (1f + InvSqrt2 + LfeGain + InvSqrt2);
                    left = (fl + InvSqrt2 * c + LfeGain * lfe + InvSqrt2 * bl) * norm;
                    right = (fr + InvSqrt2 * c + LfeGain * lfe + InvSqrt2 * br) * norm;
                    return;
                }
                case 8: // 7.1: FL, FR, C, LFE, BL, BR, SL, SR
                {
                    float c = Sanitize(src[idx + 2]);
                    float lfe = Sanitize(src[idx + 3]);
                    float bl = Sanitize(src[idx + 4]);
                    float br = Sanitize(src[idx + 5]);
                    float sl = Sanitize(src[idx + 6]);
                    float sr = Sanitize(src[idx + 7]);
                    const float norm = 1f / (1f + InvSqrt2 + LfeGain + InvSqrt2 + InvSqrt2);
                    left = (fl + InvSqrt2 * c + LfeGain * lfe + InvSqrt2 * bl + InvSqrt2 * sl) * norm;
                    right = (fr + InvSqrt2 * c + LfeGain * lfe + InvSqrt2 * br + InvSqrt2 * sr) * norm;
                    return;
                }
                default: // Generic >2 channel fallback
                {
                    float l = fl;
                    float r = fr;
                    float lWeight = 1f;
                    float rWeight = 1f;
                    for (int ch = 2; ch < channels; ch++)
                    {
                        float s = Sanitize(src[idx + ch]);
                        if (ch == 2)
                        {
                            l += InvSqrt2 * s;
                            r += InvSqrt2 * s;
                            lWeight += InvSqrt2;
                            rWeight += InvSqrt2;
                        }
                        else if (ch % 2 == 0)
                        {
                            l += 0.5f * s;
                            lWeight += 0.5f;
                        }
                        else
                        {
                            r += 0.5f * s;
                            rWeight += 0.5f;
                        }
                    }
                    left = l / lWeight;
                    right = r / rWeight;
                    return;
                }
            }
        }
    }

    private void ApplyReplayGainIfEnabled(string fileName, short[] samples)
    {
        if (ProcessReplayGain == ReplayGainMode.None || samples.Length == 0)
            return;

        var rg = AudioTagReader.ReadReplayGainInfo(fileName);
        double? db;
        double? peak;
        if (ProcessReplayGain == ReplayGainMode.Track)
        {
            db = rg.TrackGainDb ?? rg.AlbumGainDb;
            peak = rg.TrackGainDb.HasValue ? rg.TrackPeak : rg.AlbumPeak;
        }
        else
        {
            db = rg.AlbumGainDb ?? rg.TrackGainDb;
            peak = rg.AlbumGainDb.HasValue ? rg.AlbumPeak : rg.TrackPeak;
        }

        ApplyReplayGain(samples, db, peak);
    }

    internal static void ApplyReplayGain(short[] samples, double? gainDb, double? peak)
    {
        if (samples.Length == 0 || !gainDb.HasValue || !double.IsFinite(gainDb.Value))
            return;

        double clampedDb = Math.Clamp(gainDb.Value, MinReplayGainDb, MaxReplayGainDb);
        double gain = Math.Pow(10.0, clampedDb / 20.0);

        if (gain > 1.0)
        {
            if (peak.HasValue && double.IsFinite(peak.Value) && peak.Value > 0.0)
            {
                gain = Math.Min(gain, 1.0 / peak.Value);
            }

            // Guard against clipping even when peak tag is missing or underestimated.
            int maxAbs = 0;
            for (int i = 0; i < samples.Length; i++)
            {
                int abs = samples[i] == short.MinValue ? short.MaxValue : Math.Abs(samples[i]);
                if (abs > maxAbs) maxAbs = abs;
            }
            if (maxAbs > 0)
            {
                gain = Math.Min(gain, (double)short.MaxValue / maxAbs);
            }
        }

        if (Math.Abs(gain - 1.0) <= 0.0001) return;

        for (int i = 0; i < samples.Length; i++)
            samples[i] = ClampToInt16(samples[i] * gain);
    }

    private static void WriteShortArrayChunked(
        WavWriter writer,
        short[] samples,
        int offsetSamples,
        int countSamples,
        CancellationToken ct,
        IProgress<double>? progress = null,
        double maxProgressPercent = 100.0)
    {
        if (countSamples <= 0) return;

        int chunkShorts = CdSectorBytes / 2;
        var chunk = new short[chunkShorts];
        int written = 0;
        int lastPct = -1;

        while (written < countSamples)
        {
            ct.ThrowIfCancellationRequested();
            int take = Math.Min(chunkShorts, countSamples - written);
            Array.Copy(samples, offsetSamples + written, chunk, 0, take);
            writer.WriteSamples(chunk, take * BytesPerSample);
            written += take;

            if (progress is not null)
            {
                int pct = (int)Math.Clamp((double)written / countSamples * maxProgressPercent, 0, maxProgressPercent);
                if (pct != lastPct)
                {
                    lastPct = pct;
                    progress.Report(pct);
                }
            }
        }
    }

    internal static short[] BytesToShorts(ReadOnlySpan<byte> bytes)
    {
        int frameCount = bytes.Length / BytesPerFrame;
        int sampleCount = frameCount * Channels;
        var shorts = new short[sampleCount];
        MemoryMarshal.Cast<byte, short>(bytes[..(frameCount * BytesPerFrame)]).CopyTo(shorts);
        return shorts;
    }

    private static short ClampToInt16(double value)
    {
        if (!double.IsFinite(value)) return 0;
        if (value >= short.MaxValue) return short.MaxValue;
        if (value <= short.MinValue) return short.MinValue;
        return (short)Math.Round(value);
    }

    private WavWriter CreateTempWriter(string sourceFile, int part)
    {
        var baseName = Path.GetFileNameWithoutExtension(sourceFile);
        string path;
        if (!string.IsNullOrWhiteSpace(TempDirectory))
        {
            Directory.CreateDirectory(TempDirectory);
            var safe = Utilities.PathHelper.ReplaceInvalidFileNameChars($"{baseName}-{part}");
            if (string.IsNullOrWhiteSpace(safe))
                safe = "Track";
            path = Path.Combine(TempDirectory, $"{safe}_{Guid.NewGuid():N}.wav");
        }
        else
        {
            path = SettingsService.Default.GetTempRipFileName($"{baseName}-{part}", ".wav");
        }
        return new WavWriter(path, TargetSampleRate, Channels, 16);
    }

    private void WriteSilence(WavWriter writer, float seconds)
    {
        if (seconds <= 0f) return;
        int bytes = (int)(TargetSampleRate * BytesPerFrame * seconds);
        writer.WriteSilence(bytes);
    }

    private void WriteSilenceAndClose(WavWriter writer, float secondsPostGap)
    {
        WriteSilence(writer, secondsPostGap);
        writer.Close();
    }

    public void Dispose()
    {
        _cachedNextSamples = null;
        _pendingCrossfadeTail = null;
        _nextStartSampleOffset = 0;
        GC.SuppressFinalize(this);
    }
}

public static class AudioConverter
{
    public static Task<string> ConvertToWavAsync(
        string sourceFile,
        ReplayGainMode replayGain = ReplayGainMode.None,
        float preGapSeconds = 0f,
        float postGapSeconds = 0f,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            using var converter = new CrossfadingAudioConverter
            {
                TargetSampleRate = 44100,
                ProcessReplayGain = replayGain
            };
            return converter.ToWav(sourceFile, preGapSeconds, postGapSeconds, progress, ct);
        }, ct);
    }

    public static Task<string[]> SplitAudioByCueAsync(
        string audioFile,
        double[] splitPositionsSeconds,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            using var converter = new CrossfadingAudioConverter
            {
                TargetSampleRate = 44100
            };
            return converter.ToWav(audioFile, splitPositionsSeconds, 0f, 0f, progress, ct);
        }, ct);
    }
}
