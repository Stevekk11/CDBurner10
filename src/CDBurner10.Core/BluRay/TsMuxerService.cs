using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CDBurner10.Core.Settings;

namespace CDBurner10.Core.BluRay;

/// <summary>
/// Wrapper around <c>tsMuxeR.exe</c> (<c>https://github.com/teaching-droid/tsMuxer</c>)
/// providing executable discovery, JSON media/BDMV inspection, Blu-ray muxing, and
/// byte-for-byte <c>--bdmv-to-iso</c> UDF 2.50 ISO generation.
/// </summary>
public static partial class TsMuxerService
{
    public const string RepoUrl = "https://github.com/teaching-droid/tsMuxer";

    public const string InstallHint =
        "tsMuxeR (v4.0+ from https://github.com/teaching-droid/tsMuxer) was not found. " +
        "Place tsMuxeR.exe next to CDBurner10.exe, in native\\tsMuxeR.exe, or on your PATH.";

    private static readonly object LocatorLock = new();
    private static string? _cachedPath;

    [GeneratedRegex(@"^\s*(\d+(?:\.\d+)?)\s*%\s*complete", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex PercentRegex();

    public static bool IsAvailable => FindTsMuxer() is not null;

    public static string? TsMuxerPath => FindTsMuxer();

    public static void ResetToolCache()
    {
        lock (LocatorLock)
        {
            _cachedPath = null;
        }
    }

    public static string? FindTsMuxer()
    {
        lock (LocatorLock)
        {
            if (!string.IsNullOrWhiteSpace(_cachedPath) && File.Exists(_cachedPath))
                return _cachedPath;

            _cachedPath = DiscoverTsMuxer();
            return _cachedPath;
        }
    }

    private static string? DiscoverTsMuxer()
    {
        foreach (string candidate in GetCandidates())
        {
            try
            {
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
            catch
            {
                // Ignore malformed paths.
            }
        }

        return null;
    }

    private static IEnumerable<string> GetCandidates()
    {
        string? envOverride = Environment.GetEnvironmentVariable("TSMUXER_PATH");
        if (!string.IsNullOrWhiteSpace(envOverride))
            yield return envOverride.Trim();

        string baseDir = AppContext.BaseDirectory;
        yield return Path.Combine(baseDir, "tsMuxeR.exe");
        yield return Path.Combine(baseDir, "native", "tsMuxeR.exe");
        yield return Path.Combine(baseDir, "tools", "tsMuxeR.exe");

        // Walk up ancestor directories so debug builds and test runners locate repo native\tsMuxeR.exe.
        var dir = new DirectoryInfo(baseDir);
        for (int depth = 0; depth < 7 && dir?.Parent is not null; depth++)
        {
            dir = dir.Parent;
            yield return Path.Combine(dir.FullName, "native", "tsMuxeR.exe");
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            yield return Path.Combine(localAppData, "CDBurner10", "tools", "tsMuxeR.exe");
            yield return Path.Combine(localAppData, "Programs", "tsMuxeR", "tsMuxeR.exe");
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string entry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                yield return Path.Combine(entry.Trim('"'), "tsMuxeR.exe");
            }
        }
    }

    /// <summary>Inspects tracks and duration of a container/elementary media file using <c>tsMuxeR --json</c>.</summary>
    public static async Task<TsMuxerSourceInfo> ProbeSourceAsync(string filePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"Media file not found: '{fullPath}'.", fullPath);

        string exe = FindTsMuxer() ?? throw new InvalidOperationException(InstallHint);
        var res = await RunCaptureAsync(exe, ["--json", fullPath], ct).ConfigureAwait(false);
        if (res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.StdOut))
        {
            string detail = string.IsNullOrWhiteSpace(res.StdErr) ? res.StdOut : res.StdErr;
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(detail)
                    ? $"tsMuxeR failed to inspect '{Path.GetFileName(fullPath)}'."
                    : detail.Trim());
        }

        return ParseSourceJson(fullPath, res.StdOut);
    }

    /// <summary>Inspects titles inside a Blu-ray folder or ISO image using <c>tsMuxeR --json</c>.</summary>
    public static async Task<TsMuxerDiscInfo> ProbeDiscAsync(string bdmvOrIsoPath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bdmvOrIsoPath);
        string exe = FindTsMuxer() ?? throw new InvalidOperationException(InstallHint);
        var res = await RunCaptureAsync(exe, ["--json", bdmvOrIsoPath], ct).ConfigureAwait(false);
        if (res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.StdOut))
        {
            string detail = string.IsNullOrWhiteSpace(res.StdErr) ? res.StdOut : res.StdErr;
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(detail)
                    ? $"tsMuxeR could not inspect Blu-ray source '{bdmvOrIsoPath}'."
                    : detail.Trim());
        }

        return ParseDiscJson(bdmvOrIsoPath, res.StdOut);
    }

    internal static TsMuxerSourceInfo ParseSourceJson(string sourcePath, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        double durationSec = root.TryGetProperty("durationSeconds", out var durProp) &&
                             durProp.ValueKind == JsonValueKind.Number
            ? durProp.GetDouble()
            : 0;

        var tracks = new List<TsMuxerTrackInfo>();
        if (root.TryGetProperty("tracks", out var tracksEl) && tracksEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in tracksEl.EnumerateArray())
            {
                int id = t.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out int parsedId) ? parsedId : 0;
                string kind = t.TryGetProperty("kind", out var kEl) ? kEl.GetString() ?? string.Empty : string.Empty;
                string type = t.TryGetProperty("type", out var tyEl) ? tyEl.GetString() ?? string.Empty : string.Empty;
                string codec = t.TryGetProperty("codec", out var cEl) ? cEl.GetString() ?? string.Empty : string.Empty;
                string info = t.TryGetProperty("info", out var iEl) ? iEl.GetString() ?? string.Empty : string.Empty;
                string? lang = t.TryGetProperty("language", out var lEl) ? lEl.GetString() : null;
                int delayMs = t.TryGetProperty("delayMs", out var dEl) && dEl.TryGetInt32(out int parsedDelay)
                    ? parsedDelay
                    : 0;

                tracks.Add(new TsMuxerTrackInfo(id, kind, type, codec, info, lang, delayMs));
            }
        }

        return new TsMuxerSourceInfo(
            sourcePath,
            durationSec > 0 ? TimeSpan.FromSeconds(durationSec) : TimeSpan.Zero,
            tracks);
    }

    internal static TsMuxerDiscInfo ParseDiscJson(string sourcePath, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string disc = root.TryGetProperty("disc", out var dEl) ? dEl.GetString() ?? "Blu-ray" : "Blu-ray";
        var titles = new List<TsMuxerDiscTitleInfo>();
        if (root.TryGetProperty("titles", out var titlesEl) && titlesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in titlesEl.EnumerateArray())
            {
                int num = t.TryGetProperty("number", out var nEl) && nEl.TryGetInt32(out int n) ? n : 0;
                string playlist = t.TryGetProperty("playlist", out var pEl) ? pEl.GetString() ?? string.Empty : string.Empty;
                double durSec = t.TryGetProperty("durationSeconds", out var durEl) && durEl.ValueKind == JsonValueKind.Number
                    ? durEl.GetDouble()
                    : 0;
                int chCount = t.TryGetProperty("chapterCount", out var cEl) && cEl.TryGetInt32(out int ch) ? ch : 0;
                bool isMain = t.TryGetProperty("main", out var mEl) && mEl.ValueKind == JsonValueKind.True;
                int lines = t.TryGetProperty("pictureLines", out var lEl) && lEl.TryGetInt32(out int ln) ? ln : 0;

                var langs = new List<string>();
                if (t.TryGetProperty("audioLanguages", out var langArr) && langArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var l in langArr.EnumerateArray())
                    {
                        if (l.GetString() is { } s && !string.IsNullOrWhiteSpace(s))
                            langs.Add(s);
                    }
                }

                titles.Add(new TsMuxerDiscTitleInfo(
                    num,
                    playlist,
                    durSec > 0 ? TimeSpan.FromSeconds(durSec) : TimeSpan.Zero,
                    chCount,
                    langs,
                    isMain,
                    lines));
            }
        }

        return new TsMuxerDiscInfo(sourcePath, disc, titles);
    }

    internal static string MapDiscSizeKeyword(BluRayDiscType discType) => discType switch
    {
        BluRayDiscType.Bd50 => "bd50",
        _ => "bd25"
    };

    internal static string SanitizeDiscLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
            return "MY_BLURAY";

        string cleaned = new(label.Trim()
            .Where(c => c >= 0x20 && "\"\\/:*?<>|;".IndexOf(c) < 0)
            .ToArray());
        if (string.IsNullOrWhiteSpace(cleaned))
            return "MY_BLURAY";

        return cleaned.Length > 32 ? cleaned[..32] : cleaned;
    }

    internal static IReadOnlyList<string> BuildBdmvToIsoArgs(
        string bdmvRoot,
        string outputIsoPath,
        string volumeLabel,
        BluRayDiscType targetDisc,
        bool keepExtraFiles)
    {
        var args = new List<string>
        {
            "--bdmv-to-iso",
            $"--label={SanitizeDiscLabel(volumeLabel)}",
            $"--disc-size={MapDiscSizeKeyword(targetDisc)}"
        };
        if (keepExtraFiles)
            args.Add("--keep-extra-files");
        args.Add(bdmvRoot);
        args.Add(outputIsoPath);
        return args;
    }

    internal static string BuildMetaContent(
        IReadOnlyList<TsMuxerInputTrack> tracks,
        TsMuxerBluRayMuxOptions options)
    {
        if (tracks.Count == 0)
            throw new ArgumentException("At least one input track is required.", nameof(tracks));

        string label = SanitizeDiscLabel(options.VolumeLabel);
        var muxOpt = new StringBuilder();
        muxOpt.Append("MUXOPT --no-pcr-on-video-pid --new-audio-pes --blu-ray");
        muxOpt.Append($" --label=\"{label}\"");
        if (options.EnforceDiscSizeLimit)
            muxOpt.Append($" --disc-size={MapDiscSizeKeyword(options.TargetDisc)}");
        muxOpt.Append(" --vbr");
        if (options.AutoChaptersMinutes > 0)
            muxOpt.Append($" --auto-chapters={options.AutoChaptersMinutes}");
        muxOpt.Append(" --vbv-len=500 --start-time=27000000");
        if (options.MplsOffset > 0)
            muxOpt.Append($" --mplsOffset={options.MplsOffset}");
        if (options.M2tsOffset > 0)
            muxOpt.Append($" --m2tsOffset={options.M2tsOffset}");
        if (options.InsertBlankPlaylist)
            muxOpt.Append(" --insertBlankPL");

        var sb = new StringBuilder();
        sb.AppendLine(muxOpt.ToString());

        foreach (var track in tracks)
        {
            string quotedPath = $"\"{track.SourcePath.Replace('\\', '/').Replace("\"", "\\\"")}\"";
            var line = new StringBuilder();
            line.Append(track.Codec).Append(", ").Append(quotedPath);

            if (track.TrackId is > 0)
                line.Append($", track={track.TrackId.Value}");

            if (track.IsH264)
                line.Append(", insertSEI, contSPS");

            if (!string.IsNullOrWhiteSpace(track.Fps))
                line.Append($", fps={track.Fps}");

            if (track.DelayMs != 0 && track.Codec.StartsWith("A_", StringComparison.OrdinalIgnoreCase))
                line.Append($", timeshift={track.DelayMs}ms");

            if (track.IsSubtitleText)
            {
                int width = track.VideoWidth > 0 ? track.VideoWidth : 1920;
                int height = track.VideoHeight > 0 ? track.VideoHeight : 1080;
                int fontSize = height >= 1000 ? 65 : 46;
                line.Append($", font-name=\"Arial\", font-size={fontSize}, font-color=0xffffffff, bottom-offset=24, font-border=4, fadein-time=0.25, fadeout-time=0.25, line-spacing=1.0, video-width={width}, video-height={height}");
            }

            if (!string.IsNullOrWhiteSpace(track.Language) &&
                !string.Equals(track.Language, "und", StringComparison.OrdinalIgnoreCase))
            {
                line.Append($", lang={track.Language.Trim()}");
            }

            sb.AppendLine(line.ToString());
        }

        return sb.ToString();
    }

    /// <summary>Wraps an existing BDMV disc root into a UDF 2.50 ISO image via <c>tsMuxeR --bdmv-to-iso</c>.</summary>
    public static async Task ConvertBdmvToIsoAsync(
        string bdmvRoot,
        string outputIsoPath,
        string volumeLabel,
        BluRayDiscType targetDisc,
        bool keepExtraFiles,
        Action<double>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bdmvRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputIsoPath);

        string exe = FindTsMuxer() ?? throw new InvalidOperationException(InstallHint);
        string? outDir = Path.GetDirectoryName(outputIsoPath);
        if (!string.IsNullOrWhiteSpace(outDir))
            Directory.CreateDirectory(outDir);

        IReadOnlyList<string> args = BuildBdmvToIsoArgs(bdmvRoot, outputIsoPath, volumeLabel, targetDisc, keepExtraFiles);
        await RunWithProgressAsync(exe, args, progress, ct).ConfigureAwait(false);
    }

    /// <summary>Executes a tsMuxeR <c>.meta</c> Blu-ray mux job to a BDMV folder or direct <c>.iso</c> file.</summary>
    public static async Task RunMuxAsync(
        string metaContent,
        string outputTarget,
        Action<double>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(metaContent);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputTarget);

        string exe = FindTsMuxer() ?? throw new InvalidOperationException(InstallHint);

        if (outputTarget.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
        {
            string? isoDir = Path.GetDirectoryName(outputTarget);
            if (!string.IsNullOrWhiteSpace(isoDir))
                Directory.CreateDirectory(isoDir);
        }
        else
        {
            Directory.CreateDirectory(outputTarget);
        }

        string tempMetaDir = Path.Combine(SettingsService.Default.GetTempDirectory(), "tsMuxeR");
        Directory.CreateDirectory(tempMetaDir);
        string metaPath = Path.Combine(tempMetaDir, $"bd_{Guid.NewGuid():N}.meta");

        try
        {
            await File.WriteAllTextAsync(metaPath, metaContent, new UTF8Encoding(false), ct).ConfigureAwait(false);
            await RunWithProgressAsync(exe, [metaPath, outputTarget], progress, ct).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (File.Exists(metaPath))
                    File.Delete(metaPath);
            }
            catch
            {
                // Best-effort cleanup of temp meta file.
            }
        }
    }

    private static async Task RunWithProgressAsync(
        string exe,
        IReadOnlyList<string> args,
        Action<double>? progress,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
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
            throw new InvalidOperationException($"Could not start tsMuxeR: {ex.Message}", ex);
        }

        using CancellationTokenRegistration reg = ct.Register(() => TryKillProcess(process));

        var logLines = new ConcurrentQueue<string>();
        void EnqueueLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            logLines.Enqueue(line.Trim());
            while (logLines.Count > 40 && logLines.TryDequeue(out _)) { }
        }

        Task stdoutTask = Task.Run(async () =>
        {
            try
            {
                while (await process.StandardOutput.ReadLineAsync() is { } line)
                {
                    Match m = PercentRegex().Match(line);
                    if (m.Success &&
                        double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
                    {
                        progress?.Invoke(Math.Clamp(pct / 100.0, 0.0, 1.0));
                    }
                    else
                    {
                        EnqueueLine(line);
                    }
                }
            }
            catch
            {
                // Ignored when process exits/is killed.
            }
        }, CancellationToken.None);

        Task stderrTask = Task.Run(async () =>
        {
            try
            {
                while (await process.StandardError.ReadLineAsync() is { } line)
                {
                    EnqueueLine(line);
                }
            }
            catch
            {
                // Ignored when process exits/is killed.
            }
        }, CancellationToken.None);

        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(process);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            throw;
        }

        await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);

        // Exit code 7 means --scan completed with warnings; all other non-zero codes are failures.
        if (process.ExitCode != 0 && process.ExitCode != 7)
        {
            string tail = string.Join(Environment.NewLine, logLines);
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(tail)
                    ? $"tsMuxeR failed with exit code {process.ExitCode}."
                    : $"tsMuxeR failed (exit code {process.ExitCode}):{Environment.NewLine}{tail}");
        }

        progress?.Invoke(1.0);
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunCaptureAsync(
        string exe,
        IReadOnlyList<string> args,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string arg in args)
            psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi };
        process.Start();
        using CancellationTokenRegistration reg = ct.Register(() => TryKillProcess(process));

        Task<string> outTask = process.StandardOutput.ReadToEndAsync(ct);
        Task<string> errTask = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        return (process.ExitCode, await outTask.ConfigureAwait(false), await errTask.ConfigureAwait(false));
    }

    private static void TryKillProcess(Process process)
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
}
