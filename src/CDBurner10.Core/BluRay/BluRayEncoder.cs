using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using CDBurner10.Core.Dvd;

namespace CDBurner10.Core.BluRay;

/// <summary>
/// Prepares source video/audio streams into Blu-ray compliant H.264 / AC-3 intermediate
/// Matroska containers via FFmpeg when stream-copy remuxing is not directly possible.
/// </summary>
public static class BluRayEncoder
{
    private const int MaxAudioTracks = 8;
    private const int MaxStderrTailLines = 40;

    /// <summary>
    /// Builds FFmpeg arguments to prepare a Blu-ray compliant H.264 + AC-3 <c>.mkv</c>.
    /// When <paramref name="copyVideo"/> is true, only non-BD audio tracks are fast-converted to AC-3.
    /// </summary>
    public static string[] BuildFfmpegArguments(
        DvdSourceVideo source,
        DvdMediaInfo info,
        BluRayAuthoringOptions options,
        int videoBitrateKbps,
        bool copyVideo,
        string outputMkvPath,
        string? videoEncoderOverride = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(options);

        var args = new List<string>(40)
        {
            "-y",
            "-hide_banner",
            "-nostdin",
            "-i", source.FilePath,
            "-map", "0:v:0"
        };

        if (options.AudioSelection == DvdAudioSelection.AllTracks)
        {
            if (info.AudioStreamCount > MaxAudioTracks)
            {
                for (int i = 0; i < MaxAudioTracks; i++)
                {
                    args.Add("-map");
                    args.Add($"0:a:{i}?");
                }
            }
            else
            {
                args.Add("-map");
                args.Add("0:a?");
            }
        }
        else
        {
            args.Add("-map");
            args.Add("0:a:0?");
        }

        if (copyVideo)
        {
            args.Add("-c:v");
            args.Add("copy");
        }
        else
        {
            (int targetW, int targetH, bool interlaced) = BluRayMediaProber.GetTargetDimensions(options.Standard);
            string encoder = !string.IsNullOrWhiteSpace(videoEncoderOverride)
                ? videoEncoderOverride
                : DvdVideoConverter.DetectHardwareEncoder() ?? "libx264";

            DvdAspectRatio resolvedAspect = DvdMediaProber.ResolveAspectRatio(options.AspectRatio, info.DisplayAspectRatio);
            int clampedBitrate = Math.Clamp(
                videoBitrateKbps,
                BluRayMediaProber.MinVideoBitrateKbps,
                BluRayMediaProber.MaxVideoBitrateKbps);
            int maxrate = Math.Min(35000, (int)Math.Round(clampedBitrate * 1.25));
            int bufsize = Math.Min(30000, maxrate);

            string darPart = resolvedAspect == DvdAspectRatio.Standard4x3 ? ",setdar=4/3" : ",setdar=16/9";
            string vf =
                $"scale=trunc(iw*sar/2)*2:ih,setsar=1," +
                $"scale={targetW}:{targetH}:force_original_aspect_ratio=decrease," +
                $"pad={targetW}:{targetH}:(ow-iw)/2:(oh-ih)/2,setsar=1{darPart}";

            args.AddRange(new[] { "-vf", vf, "-pix_fmt", "yuv420p" });
            AppendVideoEncoderArgs(args, encoder, clampedBitrate, maxrate, bufsize, interlaced);
        }

        args.AddRange(new[]
        {
            "-c:a", "ac3",
            "-ar", "48000",
            "-b:a", $"{BluRayMediaProber.DefaultAc3AudioBitrateKbps}k",
            "-progress", "pipe:1",
            "-nostats",
            outputMkvPath
        });

        return args.ToArray();
    }

    private static void AppendVideoEncoderArgs(
        List<string> args,
        string encoder,
        int bitrateKbps,
        int maxrateKbps,
        int bufsizeKbps,
        bool interlaced)
    {
        string bv = $"{bitrateKbps.ToString(CultureInfo.InvariantCulture)}k";
        string maxr = $"{maxrateKbps.ToString(CultureInfo.InvariantCulture)}k";
        string bufs = $"{bufsizeKbps.ToString(CultureInfo.InvariantCulture)}k";

        args.AddRange(new[] { "-c:v", encoder, "-b:v", bv, "-maxrate", maxr, "-bufsize", bufs });

        switch (encoder)
        {
            case "h264_nvenc":
                args.AddRange(new[] { "-preset", "p4", "-profile:v", "high", "-level:v", "4.1", "-g", "24", "-bf", "3" });
                break;
            case "h264_qsv":
                args.AddRange(new[] { "-preset", "medium", "-profile:v", "high", "-level:v", "4.1", "-g", "24" });
                break;
            case "h264_amf":
                args.AddRange(new[] { "-quality", "quality", "-profile:v", "high", "-level:v", "4.1", "-g", "24" });
                break;
            case "h264_mf":
                args.AddRange(new[] { "-rate_control", "cbr", "-g", "24" });
                break;
            default:
                args.AddRange(new[]
                {
                    "-preset", "medium",
                    "-profile:v", "high",
                    "-level:v", "4.1",
                    "-x264-params", "bluray-compat=1:keyint=24:open-gop=0:slices=4"
                });
                break;
        }

        if (interlaced && encoder == "libx264")
        {
            args.AddRange(new[] { "-flags", "+ilme+ildct" });
        }
    }

    public static async Task PrepareTitleAsync(
        DvdSourceVideo source,
        DvdMediaInfo info,
        BluRayAuthoringOptions options,
        int videoBitrateKbps,
        bool copyVideo,
        string outputMkvPath,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        string ffmpeg = DvdVideoConverter.FindFfmpeg()
            ?? throw new InvalidOperationException(DvdVideoConverter.InstallHint);

        string? outDir = Path.GetDirectoryName(outputMkvPath);
        if (!string.IsNullOrWhiteSpace(outDir))
            Directory.CreateDirectory(outDir);

        string? detectedHw = copyVideo ? null : DvdVideoConverter.DetectHardwareEncoder();
        string[] args = BuildFfmpegArguments(source, info, options, videoBitrateKbps, copyVideo, outputMkvPath, detectedHw);

        var (exitCode, stderrTail) = await RunFfmpegAsync(ffmpeg, args, info.Duration, progress, ct).ConfigureAwait(false);
        if (exitCode != 0 && !copyVideo && detectedHw is not null)
        {
            // Fall back cleanly to libx264 if the GPU encoder rejects stream parameters.
            TryDelete(outputMkvPath);
            string[] swArgs = BuildFfmpegArguments(source, info, options, videoBitrateKbps, copyVideo: false, outputMkvPath, "libx264");
            (exitCode, stderrTail) = await RunFfmpegAsync(ffmpeg, swArgs, info.Duration, progress, ct).ConfigureAwait(false);
        }

        if (exitCode != 0)
        {
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(stderrTail)
                    ? $"FFmpeg Blu-ray preparation failed with exit code {exitCode}."
                    : $"FFmpeg Blu-ray preparation failed:{Environment.NewLine}{stderrTail}");
        }

        progress?.Report(1.0);
    }

    private static async Task<(int ExitCode, string StderrTail)> RunFfmpegAsync(
        string ffmpegPath,
        string[] args,
        TimeSpan duration,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string arg in args)
            psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Could not start ffmpeg: {ex.Message}", ex);
        }

        using CancellationTokenRegistration registration = ct.Register(() => TryKill(process));
        var stderrLines = new ConcurrentQueue<string>();

        Task stderrTask = Task.Run(async () =>
        {
            try
            {
                while (await process.StandardError.ReadLineAsync() is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    stderrLines.Enqueue(line.Trim());
                    while (stderrLines.Count > MaxStderrTailLines && stderrLines.TryDequeue(out _)) { }
                }
            }
            catch
            {
                // Ignored on exit/kill.
            }
        }, CancellationToken.None);

        double totalMicros = Math.Max(1.0, duration.TotalSeconds * 1_000_000.0);
        Task stdoutTask = Task.Run(async () =>
        {
            try
            {
                while (await process.StandardOutput.ReadLineAsync() is { } line)
                {
                    int sep = line.IndexOf('=');
                    if (sep <= 0) continue;
                    string key = line[..sep];
                    string val = line[(sep + 1)..];
                    if (key is "out_time_us" or "out_time_ms" &&
                        long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out long micros))
                    {
                        progress?.Report(Math.Clamp(micros / totalMicros, 0.0, 1.0));
                    }
                }
            }
            catch
            {
                // Ignored on exit/kill.
            }
        }, CancellationToken.None);

        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            throw;
        }

        await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
        return (process.ExitCode, string.Join(Environment.NewLine, stderrLines));
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Process already exited.
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}
