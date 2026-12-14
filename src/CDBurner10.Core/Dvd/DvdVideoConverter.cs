using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Ripping;

namespace CDBurner10.Core.Dvd;

public sealed record DvdAudioTrack(
    int StreamIndex,
    int Ordinal,
    string Codec,
    int Channels,
    string? Language,
    string? Title,
    int? StreamId = null,
    string? DisplayNameOverride = null)
{
    public string DisplayName => DisplayNameOverride ??
        $"{DvdVideoConverter.GetLanguageName(Language)} • {DvdVideoConverter.GetChannelName(Channels)} {Codec.ToUpperInvariant()}";
}

public sealed record DvdSubtitleTrack(
    int StreamIndex,
    int Ordinal,
    string Codec,
    string? Language,
    int? StreamId = null,
    string? DisplayNameOverride = null)
{
    public string DisplayName => DisplayNameOverride ??
        $"{DvdVideoConverter.GetLanguageName(Language)} (DVD subtitles)";
}

public sealed record DvdVideoInfo(
    TimeSpan Duration,
    int Width,
    int Height,
    IReadOnlyList<DvdAudioTrack> AudioTracks,
    IReadOnlyList<DvdSubtitleTrack> SubtitleTracks)
{
    /// <summary>Resolved DVD title number (1..99) selected for probing and conversion.</summary>
    public int TitleNumber { get; init; } = 1;

    /// <summary>Total number of titles detected on the disc (0 if unknown).</summary>
    public int TotalTitles { get; init; }

    /// <summary>Number of video angles available for the resolved title (1 = standard single-angle).</summary>
    public int AngleCount { get; init; } = 1;

    /// <summary>True when the disc exhibits Disney X-Project 99-title structural protection.</summary>
    public bool IsXProjectProtected { get; init; }

    /// <summary>Feature title numbers sharing the longest duration on multi-edition / multi-language discs.</summary>
    public IReadOnlyList<int> AlternateEditionTitles { get; init; } = [];

    /// <summary>True when the title spans multiple separate PGCs chained via Next/Post commands (e.g. episodic DVDs).</summary>
    public bool IsMultiPgcTitle { get; init; }

    /// <summary>Per-chapter metadata for the resolved title (populated from IFO or ffprobe chapters).</summary>
    public IReadOnlyList<DvdChapterInfo> Chapters { get; init; } = [];

    /// <summary>True when ffmpeg's dvdvideo demuxer needed -trim 0 (padding cells in PGC).</summary>
    public bool DisableTrim { get; init; }

    /// <summary>True when ffmpeg's dvdvideo demuxer could not open the disc directly and DvdNavigationWalker should walk it first.</summary>
    public bool UseNavigatedWalker { get; init; }

    /// <summary>True when the disc is an unfinalized DVD-R/RW with no UDF/VIDEO_TS.IFO and is recovered via raw MPEG-2 sectors.</summary>
    public bool IsUnfinalizedRaw { get; init; }

    /// <summary>True when the source is already a standalone MPEG-2 Program Stream (.mpg / .mpeg) file.</summary>
    public bool IsPreWalkedStream { get; init; }

    /// <summary>MPEG-2 PS stream ID of the primary video track (e.g. 0x1E0) when reported by ffprobe.</summary>
    public int? VideoStreamId { get; init; }

    /// <summary>Scan metadata for unfinalized DVD raw sector recovery.</summary>
    public UnfinalizedDvdScanResult? UnfinalizedScan { get; init; }
}

public enum DvdVideoEncoder
{
    /// <summary>Use hardware GPU H.264 encoding (NVENC / QSV / AMF / MediaFoundation) when available, falling back to libx264.</summary>
    Auto,

    /// <summary>Always use CPU software encoding (libx264).</summary>
    Software
}

public enum DvdMp4AspectRatio
{
    /// <summary>Preserve the aspect ratio flagged by the source DVD/stream.</summary>
    Auto,

    /// <summary>Force 16:9 widescreen display aspect ratio (fixes misflagged 4:3 DVD-recorder broadcasts).</summary>
    Widescreen16x9,

    /// <summary>Force 4:3 standard display aspect ratio.</summary>
    Standard4x3
}

public enum DvdSubtitleOutputMode
{
    /// <summary>Burn subtitles permanently into the video stream.</summary>
    BurnIn,

    /// <summary>Mux OCR-extracted subtitles as a selectable MP4 (mov_text) track.</summary>
    SelectableTrack
}

public sealed record DvdMp4Options
{
    /// <summary>DVD title number (0 = auto-select longest title, 1..99 = specific title).</summary>
    public int TitleNumber { get; init; }

    /// <summary>DVD video angle (0 = auto/default Angle 1, 1..9 = explicit angle).</summary>
    public int AngleNumber { get; init; }

    /// <summary>Chapter extraction mode when <see cref="ChapterNumber"/> is 0 (AllChapters vs EachChapterSeparately).</summary>
    public DvdChapterMode ChapterMode { get; init; } = DvdChapterMode.AllChapters;

    /// <summary>1-based DVD chapter (PTT) number to convert, or 0 to use <see cref="ChapterMode"/>.</summary>
    public int ChapterNumber { get; init; }

    /// <summary>Zero-based audio track ordinal (0 = first track).</summary>
    public int AudioOrdinal { get; init; }

    /// <summary>Zero-based subtitle track ordinal, or null for none.</summary>
    public int? SubtitleOrdinal { get; init; }

    /// <summary>How DVD bitmap subtitles are included in the output MP4 (burn-in or selectable mov_text track).</summary>
    public DvdSubtitleOutputMode SubtitleOutputMode { get; init; } = DvdSubtitleOutputMode.BurnIn;

    /// <summary>Optional Tesseract OCR language code (e.g. "eng", "ces", "deu"). Null/empty auto-maps from track language.</summary>
    public string? SubtitleOcrLanguage { get; init; }

    /// <summary>Optional custom tessdata folder path containing .traineddata files.</summary>
    public string? TessdataPath { get; init; }

    public int Crf { get; init; } = 21;
    public string Preset { get; init; } = "medium";
    public bool StereoDownmix { get; init; } = true;

    /// <summary>Deinterlace frames flagged as interlaced (bwdif=0:-1:1); progressive DVDs pass through untouched.</summary>
    public bool Deinterlace { get; init; } = true;

    /// <summary>Hardware GPU acceleration (Auto) or CPU software (Software).</summary>
    public DvdVideoEncoder Encoder { get; init; } = DvdVideoEncoder.Auto;

    /// <summary>Display aspect ratio override (Auto keeps source flags; 16:9 / 4:3 overrides misflagged DVD-recorder streams).</summary>
    public DvdMp4AspectRatio AspectRatio { get; init; } = DvdMp4AspectRatio.Auto;

    /// <summary>Optional optical drive read speed cap in KB/s (0 = maximum).</summary>
    public int ReadSpeedKBps { get; init; }

    /// <summary>
    /// Stream optical single-PGC DVD reads through a 32 MB Drive Read Buffer pipe instead of direct
    /// ffmpeg -f dvdvideo reads (helps smooth laptop drive spin-down cycles and diagnose bottlenecks;
    /// keep off on seamless-branching Disney/Pixar discs to avoid cell-cut timestamp pauses).
    /// </summary>
    public bool UseReadBufferPipe { get; init; }

    /// <summary>Optional limit, mainly useful for previews and tests.</summary>
    public TimeSpan? MaxDuration { get; init; }
}

public sealed record DvdMp4Progress(
    int Percent,
    double Speed,
    double Fps,
    TimeSpan TimeRemaining,
    string Message,
    string? LogLine = null,
    int ReadBufferPercent = -1,
    double ReadSpeedKBps = 0);

/// <summary>
/// Converts the main movie of a DVD-Video ISO or VIDEO_TS folder to H.264/AAC
/// MP4 using ffmpeg. The dvdvideo demuxer selects the longest title, so menus,
/// warnings, trailers and other short titles are skipped automatically.
/// </summary>
public static class DvdVideoConverter
{
    private static readonly object LocatorLock = new();
    private static readonly SemaphoreSlim ProbeGate = new(1, 1);
    private static string? _ffmpegPath;
    private static string? _ffprobePath;
    private static bool _hwEncoderProbed;
    private static string? _hwEncoder;

    private static readonly string[] HardwareEncoderCandidates =
    [
        "h264_nvenc",
        "h264_qsv",
        "h264_amf",
        "h264_mf"
    ];

    public const string InstallHint =
        "ffmpeg was not found. Install it with 'winget install Gyan.FFmpeg' and restart CDBurner10, " +
        "or place ffmpeg.exe and ffprobe.exe next to CDBurner10.exe.";

    public static bool IsAvailable => FindFfmpeg() is not null && FindFfprobe() is not null;

    public static string? FfmpegPath => FindFfmpeg();
    public static string? FfprobePath => FindFfprobe();

    public static void ResetToolCache()
    {
        lock (LocatorLock)
        {
            _ffmpegPath = null;
            _ffprobePath = null;
            _hwEncoderProbed = false;
            _hwEncoder = null;
        }
    }

    /// <summary>
    /// Detects the best working GPU H.264 encoder in ffmpeg (NVENC → QSV → AMF → MediaFoundation).
    /// Cached after the first probe. Returns null if only CPU libx264 is available.
    /// </summary>
    public static string? DetectHardwareEncoder()
    {
        lock (LocatorLock)
        {
            if (_hwEncoderProbed) return _hwEncoder;

            _hwEncoder = DetectHardwareEncoder(HardwareEncoderCandidates);

            _hwEncoderProbed = true;
            return _hwEncoder;
        }
    }

    public static string? DetectHardwareEncoder(IEnumerable<string> candidates)
    {
        string? ffmpeg = FindFfmpeg();
        if (string.IsNullOrWhiteSpace(ffmpeg))
            return null;

        foreach (var candidate in candidates)
        {
            if (ProbeEncoder(ffmpeg, candidate))
                return candidate;
        }

        return null;
    }

    public static bool ProbeEncoder(string ffmpeg, string encoder)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var arg in new[]
                     {
                         "-hide_banner", "-loglevel", "error", "-nostdin",
                         "-f", "lavfi", "-i", "color=c=black:s=128x128:d=0.1:r=25",
                         "-frames:v", "2",
                         "-pix_fmt", "yuv420p",
                         "-c:v", encoder,
                         "-f", "null", "-"
                     })
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = Process.Start(psi);
            if (process is null) return false;
            if (!process.WaitForExit(4000))
            {
                TryKill(process);
                return false;
            }

            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public static string ResolveVideoEncoder(DvdVideoEncoder preference) =>
        preference == DvdVideoEncoder.Auto
            ? DetectHardwareEncoder() ?? "libx264"
            : "libx264";

    public static string? FindFfmpeg()
    {
        lock (LocatorLock)
        {
            if (!string.IsNullOrWhiteSpace(_ffmpegPath) && File.Exists(_ffmpegPath))
                return _ffmpegPath;

            _ffmpegPath = FindTool("ffmpeg.exe");
            return _ffmpegPath;
        }
    }

    public static string? FindFfprobe()
    {
        lock (LocatorLock)
        {
            if (!string.IsNullOrWhiteSpace(_ffprobePath) && File.Exists(_ffprobePath))
                return _ffprobePath;

            var ffmpeg = FindFfmpeg();
            if (!string.IsNullOrWhiteSpace(ffmpeg))
            {
                var sibling = Path.Combine(Path.GetDirectoryName(ffmpeg)!, "ffprobe.exe");
                if (File.Exists(sibling))
                {
                    _ffprobePath = sibling;
                    return sibling;
                }
            }

            _ffprobePath = FindTool("ffprobe.exe");
            return _ffprobePath;
        }
    }

    private static string? FindTool(string fileName)
    {
        foreach (var candidate in GetToolCandidates(fileName))
        {
            try
            {
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
            catch
            {
                // Ignore malformed PATH entries.
            }
        }

        return null;
    }

    private static IEnumerable<string> GetToolCandidates(string fileName)
    {
        yield return Path.Combine(AppContext.BaseDirectory, fileName);
        yield return Path.Combine(AppContext.BaseDirectory, "ffmpeg", fileName);
        yield return Path.Combine(AppContext.BaseDirectory, "tools", fileName);

        string? path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(path))
        {
            foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                yield return Path.Combine(directory.Trim().Trim('"'), fileName);
        }

        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string wingetPackages = Path.Combine(local, "Microsoft", "WinGet", "Packages");
        foreach (var candidate in FindInDirectories(wingetPackages, "Gyan.FFmpeg*", fileName))
            yield return candidate;

        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ffmpeg", "bin",
            fileName);
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "chocolatey", "bin", fileName);
    }

    private static IEnumerable<string> FindInDirectories(string root, string directoryPattern, string fileName)
    {
        if (!Directory.Exists(root)) yield break;

        string[] packages;
        try
        {
            packages = Directory.GetDirectories(root, directoryPattern, SearchOption.TopDirectoryOnly);
        }
        catch
        {
            yield break;
        }

        foreach (var package in packages)
        {
            List<string> matches;
            try
            {
                matches = Directory.EnumerateFiles(package, fileName, SearchOption.AllDirectories).ToList();
            }
            catch
            {
                continue;
            }

            foreach (var match in matches)
                yield return match;
        }
    }

    /// <summary>
    /// Normalizes a DVD source: optical drive letters ("E", "E:", "E:\", "\\.\E:") become "E:"
    /// (without trailing backslash, which libdvdnav requires on Windows),
    /// VIDEO_TS folders become their parent disc root, and ISO files are returned as full paths.
    /// </summary>
    public static string NormalizeSource(string path)
    {
        string trimmedInput = path.Trim();
        if (TryExtractDriveLetter(trimmedInput, out char driveLetter))
            return $"{char.ToUpperInvariant(driveLetter)}:";

        string full = Path.GetFullPath(trimmedInput);
        if (!Directory.Exists(full)) return full;

        string trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string name = Path.GetFileName(trimmed);
        if (name.Equals("VIDEO_TS", StringComparison.OrdinalIgnoreCase))
            return Path.GetDirectoryName(trimmed) ?? trimmed;

        if (Directory.Exists(Path.Combine(full, "VIDEO_TS")))
            return full;

        return full;
    }

    public static string GetDriveSourcePath(string driveLetter)
    {
        if (TryExtractDriveLetter(driveLetter, out char letter))
            return $"{char.ToUpperInvariant(letter)}:";
        throw new ArgumentException($"Invalid optical drive letter '{driveLetter}'.", nameof(driveLetter));
    }

    public static bool TryExtractDriveLetter(string? input, out char letter)
    {
        letter = '\0';
        if (string.IsNullOrWhiteSpace(input)) return false;

        string s = input.Trim();
        if (s.StartsWith(@"\\.\", StringComparison.Ordinal))
            s = s[4..];

        if (s.Length == 1 && char.IsAsciiLetter(s[0]))
        {
            letter = char.ToUpperInvariant(s[0]);
            return true;
        }

        if (s.Length == 2 && char.IsAsciiLetter(s[0]) && s[1] == ':')
        {
            letter = char.ToUpperInvariant(s[0]);
            return true;
        }

        if (s.Length == 3 && char.IsAsciiLetter(s[0]) && s[1] == ':' && (s[2] == '\\' || s[2] == '/'))
        {
            letter = char.ToUpperInvariant(s[0]);
            return true;
        }

        return false;
    }

    public static string GetSuggestedDriveOutputName(string driveLetter)
    {
        try
        {
            if (TryExtractDriveLetter(driveLetter, out char letter))
            {
                var di = new DriveInfo($"{letter}:\\");
                if (di.IsReady && !string.IsNullOrWhiteSpace(di.VolumeLabel))
                {
                    var invalid = Path.GetInvalidFileNameChars();
                    string clean = new string(di.VolumeLabel.Trim().Where(c => !invalid.Contains(c)).ToArray()).Trim();
                    if (!string.IsNullOrWhiteSpace(clean))
                        return clean;
                }
            }
        }
        catch
        {
            // Fall back to default name.
        }

        return "DVDMovie";
    }

    public static void ValidateSource(string source)
    {
        if (string.IsNullOrWhiteSpace(source))
            throw new InvalidOperationException("Select an optical drive, a DVD-Video ISO file, or a VIDEO_TS folder.");

        string normalized = NormalizeSource(source);
        if (TryExtractDriveLetter(normalized, out char letter))
        {
            string driveRoot = $"{letter}:\\";
            if (File.Exists(Path.Combine(driveRoot, "VIDEO_TS", "VIDEO_TS.IFO")))
                return;
            if (UnfinalizedDvdReader.TryScanDrive(letter.ToString(), out _))
                return;
            throw new InvalidOperationException(
                $"Drive {driveRoot} does not contain a DVD-Video VIDEO_TS.IFO file or readable raw MPEG-2 video.");
        }

        if (File.Exists(normalized)) return;

        if (Directory.Exists(normalized))
        {
            string videoTs = Directory.Exists(Path.Combine(normalized, "VIDEO_TS"))
                ? Path.Combine(normalized, "VIDEO_TS")
                : normalized;
            if (File.Exists(Path.Combine(videoTs, "VIDEO_TS.IFO")))
                return;
            throw new InvalidOperationException(
                "The selected drive or folder does not contain a DVD-Video VIDEO_TS.IFO file.");
        }

        throw new InvalidOperationException($"The source '{source}' was not found.");
    }

    public static Task<DvdVideoInfo> ProbeAsync(string source, CancellationToken ct = default) =>
        ProbeAsync(source, titleNumber: 0, ct);

    public static bool IsMpegStreamFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        string ext = Path.GetExtension(path.Trim());
        return ext.Equals(".mpg", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".mpeg", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".m2p", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<DvdVideoInfo> ProbeAsync(
        string source,
        int titleNumber,
        CancellationToken ct = default,
        bool enableMenuVmProbe = false,
        string? preferredLanguage = null,
        IProgress<string>? statusProgress = null)
    {
        if (string.IsNullOrWhiteSpace(source))
            throw new InvalidOperationException(
                "Select an optical drive, a DVD-Video ISO/MPG file, or a VIDEO_TS folder.");

        string ffprobe = FindFfprobe() ?? throw new InvalidOperationException(InstallHint);
        string normalized = NormalizeSource(source);

        await ProbeGate.WaitAsync(ct);
        try
        {
            return await ProbeCoreAsync(
                source,
                normalized,
                ffprobe,
                titleNumber,
                ct,
                enableMenuVmProbe,
                preferredLanguage,
                statusProgress);
        }
        finally
        {
            ProbeGate.Release();
        }
    }

    private static async Task<DvdVideoInfo> ProbeCoreAsync(
        string source,
        string normalized,
        string ffprobe,
        int titleNumber,
        CancellationToken ct,
        bool enableMenuVmProbe,
        string? preferredLanguage,
        IProgress<string>? statusProgress)
    {

        // If this is an optical drive without a finalized VIDEO_TS.IFO filesystem, check for
        // raw MPEG-2 Program Stream sectors on an unfinalized DVD-R / DVD+R / DVD-RW.
        if (TryExtractDriveLetter(normalized, out char driveLetter) &&
            !File.Exists(Path.Combine($"{driveLetter}:\\", "VIDEO_TS", "VIDEO_TS.IFO")))
        {
            UnfinalizedDvdScanResult? scan = null;
            bool foundRaw = await Task.Run(() => UnfinalizedDvdReader.TryScanDrive(driveLetter.ToString(), out scan),
                ct);
            if (!foundRaw || scan is null)
                throw new InvalidOperationException(
                    $"Drive {driveLetter}:\\ does not contain a DVD-Video VIDEO_TS.IFO file or readable raw MPEG-2 video.");

            return await ProbeUnfinalizedDriveAsync(ffprobe, driveLetter.ToString(), scan, ct);
        }

        ValidateSource(source);

        // Standalone MPEG-2 Program Stream (.mpg / .mpeg) extracted via Main Movie or Unfinalized DVD recovery:
        if (!TryExtractDriveLetter(normalized, out _) && IsMpegStreamFile(normalized) && File.Exists(normalized))
        {
            var mpegArgs = new[]
            {
                "-v", "error",
                "-show_entries",
                "format=duration:stream=index,id,codec_type,codec_name,channels,width,height,duration:stream_tags=language,title,DURATION",
                "-of", "json",
                normalized
            };
            var mpegRes = await RunCaptureAsync(ffprobe, mpegArgs, ct);
            if (mpegRes.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(mpegRes.StdErr)
                        ? "ffprobe could not read the MPEG-2 video stream."
                        : mpegRes.StdErr.Trim());
            }

            return ParseProbeJson(mpegRes.StdOut) with
            {
                TitleNumber = 1,
                TotalTitles = 1,
                IsPreWalkedStream = true
            };
        }

        // ffmpeg's dvdvideo demuxer defaults -title 0 to Title 1 (which is often a 0-second
        // dummy/padding title on commercial DVDs). Enumerate titles via libdvdnav first so
        // auto-selection reliably picks the true longest title.
        int resolvedTitle = titleNumber;
        IReadOnlyList<DvdTitleInfo>? navTitles = null;
        if (DvdNavigationWalker.IsAvailable)
        {
            try
            {
                statusProgress?.Report("Scanning DVD IFO title table...");
                navTitles = await Task.Run(() => DvdNavigationWalker.EnumerateTitles(normalized), ct);
                if (navTitles.Count > 0 && resolvedTitle <= 0)
                {
                    int? vmTitle = null;
                    if (enableMenuVmProbe)
                    {
                        using var vmTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        vmTimeoutCts.CancelAfter(TimeSpan.FromMilliseconds(11000));
                        var vmTask = Task.Run(() => DvdNavigationWalker.ProbeMainTitleViaMenuVm(normalized, navTitles, ct: vmTimeoutCts.Token, preferredLanguage: preferredLanguage, statusProgress: statusProgress), CancellationToken.None);
                        var completed = await Task.WhenAny(vmTask, Task.Delay(11000, ct));
                        if (completed == vmTask)
                        {
                            vmTitle = await vmTask;
                        }
                        else
                        {
                            vmTimeoutCts.Cancel();
                            await Task.WhenAny(vmTask, Task.Delay(500, ct));
                        }
                    }
                    resolvedTitle = vmTitle ?? DvdNavigationWalker.SelectMainTitle(navTitles).TitleNumber;
                }
            }
            catch
            {
                // Continue with ffprobe if libdvdnav enumeration is unavailable for this source.
            }
        }

        int totalTitles = navTitles?.Count ?? 0;
        var matchedNavTitle = navTitles?.FirstOrDefault(t => t.TitleNumber == (resolvedTitle > 0 ? resolvedTitle : 1));
        int resolvedAngleCount = matchedNavTitle?.Angles ?? 1;
        bool isMultiPgcTitle = matchedNavTitle?.IsMultiPgc ?? false;
        IReadOnlyList<DvdChapterInfo> ifoChapters = matchedNavTitle?.Chapters ?? [];
        bool isXProject = DvdNavigationWalker.IsXProject99TitleProtected(navTitles);
        IReadOnlyList<int> editionTitles = DvdNavigationWalker.HasMultipleSameDurationFeatureTitles(navTitles)
            ? DvdNavigationWalker.GetSameDurationFeatureTitles(navTitles).Select(t => t.TitleNumber).ToArray()
            : [];
        statusProgress?.Report(resolvedTitle > 0
            ? $"Inspecting Title {resolvedTitle} streams..."
            : "Inspecting DVD streams...");
        var result = await RunFfprobeDvdAsync(ffprobe, normalized, resolvedTitle, disableTrim: false, ct);
        if (result.ExitCode == 0)
        {
            var parsed = ParseProbeJson(result.StdOut);
            return parsed with
            {
                TitleNumber = resolvedTitle > 0 ? resolvedTitle : 1,
                TotalTitles = totalTitles,
                AngleCount = Math.Max(1, resolvedAngleCount),
                IsXProjectProtected = isXProject,
                AlternateEditionTitles = editionTitles,
                IsMultiPgcTitle = isMultiPgcTitle,
                Chapters = ifoChapters.Count > 0 ? ifoChapters : parsed.Chapters
            };
        }

        // Retry with -trim 0 when ffmpeg reports padding cells ("looks empty" / "-trim").
        if (NeedsTrimDisabled(result.StdErr))
        {
            var retry = await RunFfprobeDvdAsync(ffprobe, normalized, resolvedTitle, disableTrim: true, ct);
            if (retry.ExitCode == 0)
            {
                var parsed = ParseProbeJson(retry.StdOut);
                return parsed with
                {
                    TitleNumber = resolvedTitle > 0 ? resolvedTitle : 1,
                    TotalTitles = totalTitles,
                    AngleCount = Math.Max(1, resolvedAngleCount),
                    IsXProjectProtected = isXProject,
                    AlternateEditionTitles = editionTitles,
                    IsMultiPgcTitle = isMultiPgcTitle,
                    Chapters = ifoChapters.Count > 0 ? ifoChapters : parsed.Chapters,
                    DisableTrim = true
                };
            }

            result = retry;
        }

        // Fallback: use our native libdvdnav walker when ffmpeg's dvdvideo demuxer cannot read the disc.
        if (navTitles is { Count: > 0 })
        {
            var selected = resolvedTitle > 0
                ? navTitles.FirstOrDefault(t => t.TitleNumber == resolvedTitle) ??
                  DvdNavigationWalker.SelectMainTitle(navTitles)
                : DvdNavigationWalker.SelectMainTitle(navTitles);
            return new DvdVideoInfo(
                selected.Duration,
                720,
                576,
                [new DvdAudioTrack(0, 0, "ac3", 2, null, "Default audio")],
                [])
            {
                TitleNumber = selected.TitleNumber,
                TotalTitles = totalTitles,
                AngleCount = Math.Max(1, selected.Angles),
                IsXProjectProtected = isXProject,
                AlternateEditionTitles = editionTitles,
                IsMultiPgcTitle = selected.IsMultiPgc,
                Chapters = selected.Chapters ?? [],
                UseNavigatedWalker = true
            };
        }

        throw new InvalidOperationException(
            string.IsNullOrWhiteSpace(result.StdErr)
                ? "ffprobe could not read the DVD-Video source."
                : result.StdErr.Trim());
    }

    private static async Task<DvdVideoInfo> ProbeUnfinalizedDriveAsync(
        string ffprobe,
        string driveLetter,
        UnfinalizedDvdScanResult scan,
        CancellationToken ct)
    {
        string tempSample = Path.Combine(Path.GetTempPath(), $"cdburner10_unfinalized_probe_{Guid.NewGuid():N}.mpg");
        try
        {
            long sampleBytes = await Task.Run(() =>
                    UnfinalizedDvdReader.ReadSampleToFile(
                        driveLetter,
                        tempSample,
                        scan.FirstMpegSector,
                        UnfinalizedDvdReader.DefaultProbeSampleBytes,
                        ct),
                ct);
            if (sampleBytes <= 0)
                throw new InvalidOperationException(
                    $"Could not read MPEG-2 sample sectors from drive {driveLetter}:\\.");

            var args = new[]
            {
                "-v", "error",
                "-show_entries",
                "format=duration,bit_rate:stream=index,id,codec_type,codec_name,channels,width,height,duration:stream_tags=language,title,DURATION",
                "-of", "json",
                tempSample
            };
            var result = await RunCaptureAsync(ffprobe, args, ct);
            if (result.ExitCode != 0)
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(result.StdErr)
                        ? "ffprobe could not inspect the raw MPEG-2 stream on the unfinalized DVD."
                        : result.StdErr.Trim());

            var parsed = ParseProbeJson(result.StdOut);
            TimeSpan estimatedDuration = parsed.Duration;

            // Estimate full disc duration from sample bitrate and reported used bytes.
            using var doc = JsonDocument.Parse(result.StdOut);
            if (scan.EstimatedTotalBytes > 0 &&
                doc.RootElement.TryGetProperty("format", out var fmt) &&
                fmt.TryGetProperty("bit_rate", out var brEl) &&
                double.TryParse(brEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture,
                    out double bitRate) &&
                bitRate > 100_000)
            {
                double estSec = scan.EstimatedTotalBytes * 8.0 / bitRate;
                if (estSec > estimatedDuration.TotalSeconds)
                    estimatedDuration = TimeSpan.FromSeconds(estSec);
            }

            return parsed with
            {
                Duration = estimatedDuration,
                TitleNumber = 1,
                TotalTitles = 1,
                IsUnfinalizedRaw = true,
                UnfinalizedScan = scan
            };
        }
        finally
        {
            TryDelete(tempSample);
        }
    }

    private static Task<(int ExitCode, string StdOut, string StdErr)> RunFfprobeDvdAsync(
        string ffprobe,
        string normalizedSource,
        int titleNumber,
        bool disableTrim,
        CancellationToken ct)
    {
        var args = new List<string>
        {
            "-v", "error",
            "-f", "dvdvideo"
        };
        if (disableTrim)
        {
            args.Add("-trim");
            args.Add("0");
        }

        if (titleNumber > 0)
        {
            args.Add("-title");
            args.Add(Math.Clamp(titleNumber, 1, 99).ToString(CultureInfo.InvariantCulture));
        }

        args.AddRange(new[]
        {
            "-show_chapters",
            "-show_entries",
            "format=duration:stream=index,id,codec_type,codec_name,channels,width,height,duration:stream_tags=language,title,DURATION",
            "-of", "json",
            normalizedSource
        });

        return RunCaptureAsync(ffprobe, args, ct);
    }

    private static bool NeedsTrimDisabled(string? stderr) =>
        !string.IsNullOrWhiteSpace(stderr) &&
        (stderr.Contains("-trim", StringComparison.OrdinalIgnoreCase) ||
         stderr.Contains("looks empty", StringComparison.OrdinalIgnoreCase) ||
         stderr.Contains("padding cells", StringComparison.OrdinalIgnoreCase));

    internal static DvdVideoInfo ParseProbeJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        double durationSeconds = 0;
        if (root.TryGetProperty("format", out var format) &&
            format.TryGetProperty("duration", out var durationElement) &&
            double.TryParse(durationElement.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture,
                out var parsed) &&
            parsed > 0)
        {
            durationSeconds = parsed;
        }

        int width = 0, height = 0;
        int? videoStreamId = null;
        double fallbackStreamDuration = 0;
        var audio = new List<DvdAudioTrack>();
        var subtitles = new List<DvdSubtitleTrack>();

        if (root.TryGetProperty("streams", out var streams))
        {
            foreach (var stream in streams.EnumerateArray())
            {
                string type = stream.TryGetProperty("codec_type", out var codecType) ? codecType.GetString() ?? "" : "";
                string codec = stream.TryGetProperty("codec_name", out var codecName)
                    ? codecName.GetString() ?? ""
                    : "";
                int index = stream.TryGetProperty("index", out var idx) && idx.TryGetInt32(out var i) ? i : 0;
                string? language = GetTag(stream, "language");
                string? title = GetTag(stream, "title");

                if (fallbackStreamDuration <= 0 &&
                    stream.TryGetProperty("duration", out var streamDur) &&
                    double.TryParse(streamDur.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture,
                        out var parsedStreamDur) &&
                    parsedStreamDur > 0)
                {
                    fallbackStreamDuration = parsedStreamDur;
                }
                else if (fallbackStreamDuration <= 0 &&
                         GetTag(stream, "DURATION") is { } tagDur &&
                         TimeSpan.TryParse(tagDur, CultureInfo.InvariantCulture, out var parsedTs) &&
                         parsedTs.TotalSeconds > 0)
                {
                    fallbackStreamDuration = parsedTs.TotalSeconds;
                }

                if (type == "video" && width == 0)
                {
                    if (stream.TryGetProperty("width", out var w) && w.TryGetInt32(out var ww)) width = ww;
                    if (stream.TryGetProperty("height", out var h) && h.TryGetInt32(out var hh)) height = hh;
                    if (videoStreamId is null && stream.TryGetProperty("id", out var vidIdProp))
                        videoStreamId = DvdSubtitleOcr.ParseFfprobeStreamId(vidIdProp.GetString());
                }
                else if (type == "audio")
                {
                    int channels = stream.TryGetProperty("channels", out var c) && c.TryGetInt32(out var cc) ? cc : 0;
                    int? streamId = stream.TryGetProperty("id", out var idProp)
                        ? DvdSubtitleOcr.ParseFfprobeStreamId(idProp.GetString())
                        : null;
                    audio.Add(new DvdAudioTrack(index, audio.Count, codec, channels, language, title, streamId));
                }
                else if (type == "subtitle")
                {
                    int? streamId = stream.TryGetProperty("id", out var idProp)
                        ? DvdSubtitleOcr.ParseFfprobeStreamId(idProp.GetString())
                        : null;
                    subtitles.Add(new DvdSubtitleTrack(index, subtitles.Count, codec, language, streamId));
                }
            }
        }

        var chapters = new List<DvdChapterInfo>();
        if (root.TryGetProperty("chapters", out var chaptersEl) && chaptersEl.ValueKind == JsonValueKind.Array)
        {
            int idx = 1;
            foreach (var ch in chaptersEl.EnumerateArray())
            {
                double startSec = 0, endSec = 0;
                if (ch.TryGetProperty("start_time", out var st))
                    double.TryParse(st.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out startSec);
                if (ch.TryGetProperty("end_time", out var et))
                    double.TryParse(et.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out endSec);
                TimeSpan chDur = endSec > startSec ? TimeSpan.FromSeconds(endSec - startSec) : TimeSpan.Zero;
                chapters.Add(new DvdChapterInfo(idx++, chDur));
            }
        }

        if (durationSeconds <= 0 && fallbackStreamDuration > 0)
            durationSeconds = fallbackStreamDuration;

        return new DvdVideoInfo(
            TimeSpan.FromSeconds(durationSeconds),
            width,
            height,
            audio,
            subtitles)
        {
            Chapters = chapters,
            VideoStreamId = videoStreamId
        };
    }

    private static async Task<int?> ProbeMpegSubtitleStreamIdAsync(
        string inputPath,
        DvdSubtitleTrack selectedSubtitle,
        CancellationToken ct,
        int? excludeStreamId = null,
        IReadOnlyList<int>? allowedStreamIds = null)
    {
        if (FindFfprobe() is not { } ffprobeExe || !File.Exists(inputPath))
            return null;

        var probeArgs = new[]
        {
            "-v", "error",
            "-analyzeduration", "10000000",
            "-probesize", "50000000",
            "-show_entries", "format=duration:stream=index,id,codec_type,codec_name:stream_tags=language",
            "-of", "json",
            inputPath
        };
        var probeRes = await RunCaptureAsync(ffprobeExe, probeArgs, ct);
        if (probeRes.ExitCode != 0)
            return null;

        var mpegInfo = ParseProbeJson(probeRes.StdOut);
        return SelectMpegSubtitleStreamId(mpegInfo, selectedSubtitle, excludeStreamId, allowedStreamIds);
    }

    internal static int? SelectMpegSubtitleStreamId(
        DvdVideoInfo mpegInfo,
        DvdSubtitleTrack selectedSubtitle,
        int? excludeStreamId = null,
        IReadOnlyList<int>? allowedStreamIds = null)
    {
        bool IsAllowed(int sid) =>
            sid != excludeStreamId && (allowedStreamIds is null || allowedStreamIds.Contains(sid));

        if (!string.IsNullOrWhiteSpace(selectedSubtitle.Language))
        {
            var langMatch = mpegInfo.SubtitleTracks.FirstOrDefault(t =>
                t.StreamId is int sid &&
                IsAllowed(sid) &&
                string.Equals(t.Language, selectedSubtitle.Language, StringComparison.OrdinalIgnoreCase));
            if (langMatch?.StreamId is int matchedId)
                return matchedId;
        }

        if (selectedSubtitle.Ordinal >= 0 && selectedSubtitle.Ordinal < mpegInfo.SubtitleTracks.Count)
        {
            int? ordinalId = mpegInfo.SubtitleTracks[selectedSubtitle.Ordinal].StreamId;
            if (ordinalId is int id && IsAllowed(id))
                return id;
        }

        return null;
    }

    private static string? GetTag(JsonElement stream, string name)
    {
        if (!stream.TryGetProperty("tags", out var tags)) return null;
        return tags.TryGetProperty(name, out var value) ? value.GetString() : null;
    }

    internal static List<string> BuildFfmpegArguments(
        string normalizedSource,
        string destination,
        DvdVideoInfo info,
        DvdMp4Options options,
        string? videoEncoderOverride = null,
        bool isPreWalkedMpegStream = false,
        bool isPipedMpegStream = false,
        string? ocrSrtPath = null,
        bool isConcatDemuxer = false)
    {
        var args = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "warning"
        };

        if (isPipedMpegStream)
        {
            args.AddRange(new[]
            {
                "-fflags", "+genpts+igndts",
                "-err_detect", "ignore_err",
                "-analyzeduration", "30000000",
                "-probesize", "32000000",
                "-f", "mpeg",
                "-i", "pipe:0"
            });
        }
        else if (isConcatDemuxer)
        {
            args.AddRange(new[]
                { "-nostdin", "-fflags", "+genpts+igndts", "-err_detect", "ignore_err", "-f", "concat", "-safe", "0", "-i", normalizedSource });
        }
        else
        {
            args.Add("-nostdin");
            if (!isPreWalkedMpegStream)
            {
                args.AddRange(new[] { "-f", "dvdvideo" });
                if (info.DisableTrim)
                    args.AddRange(new[] { "-trim", "0" });
                int effectiveTitle = options.TitleNumber > 0
                    ? options.TitleNumber
                    : (info.TitleNumber > 1 ? info.TitleNumber : 0);
                if (effectiveTitle > 0)
                {
                    args.Add("-title");
                    args.Add(Math.Clamp(effectiveTitle, 1, 99).ToString(CultureInfo.InvariantCulture));
                }
                if (options.ChapterNumber > 0)
                {
                    string ch = Math.Clamp(options.ChapterNumber, 1, 99).ToString(CultureInfo.InvariantCulture);
                    args.AddRange(new[] { "-chapter_start", ch, "-chapter_end", ch });
                }
                if (options.AngleNumber > 1)
                {
                    args.Add("-angle");
                    args.Add(Math.Clamp(options.AngleNumber, 1, 9).ToString(CultureInfo.InvariantCulture));
                }
            }
            else
            {
                args.AddRange(new[]
                {
                    "-analyzeduration", "30000000",
                    "-probesize", "32000000"
                });
            }

            args.AddRange(new[] { "-i", normalizedSource });
        }

        DvdSubtitleTrack? selectedSubtitle = options.SubtitleOrdinal is int subIdx &&
                                             subIdx >= 0 && subIdx < info.SubtitleTracks.Count
            ? info.SubtitleTracks[subIdx]
            : null;

        bool hasOcrSrt = !string.IsNullOrWhiteSpace(ocrSrtPath);
        bool selectableOcrSubtitle = hasOcrSrt && options.SubtitleOutputMode == DvdSubtitleOutputMode.SelectableTrack;
        bool burnOcrSubtitle = hasOcrSrt && options.SubtitleOutputMode == DvdSubtitleOutputMode.BurnIn;
        bool burnBitmapSubtitle = !hasOcrSrt && selectedSubtitle is not null;

        if (selectableOcrSubtitle)
        {
            args.AddRange(new[] { "-i", ocrSrtPath! });
        }

        string? darFilter = options.AspectRatio switch
        {
            DvdMp4AspectRatio.Widescreen16x9 => "setdar=16/9",
            DvdMp4AspectRatio.Standard4x3 => "setdar=4/3",
            _ => null
        };
        string? aspectArg = options.AspectRatio switch
        {
            DvdMp4AspectRatio.Widescreen16x9 => "16:9",
            DvdMp4AspectRatio.Standard4x3 => "4:3",
            _ => null
        };

        // MPEG-PS demuxer (piped or pre-walked VOB) assigns 0:a:N by packet arrival order,
        // which frequently differs from IFO track order reported by ffprobe -f dvdvideo.
        // Map by MPEG stream/substream ID whenever available so language selection is exact.
        bool useMpegStreamIdMapping = isPipedMpegStream || isPreWalkedMpegStream;

        if (burnBitmapSubtitle)
        {
            string subSpec = useMpegStreamIdMapping && selectedSubtitle!.StreamId is int subId and > 0
                ? $"0:i:0x{subId:X}"
                : $"0:s:{selectedSubtitle!.Ordinal}";
            string postOverlay = darFilter is not null ? $",{darFilter}[v]" : "[v]";
            string filter = options.Deinterlace
                ? $"[0:v]bwdif=0:-1:1[v0];[v0][{subSpec}]overlay=eof_action=pass{postOverlay}"
                : $"[0:v][{subSpec}]overlay=eof_action=pass{postOverlay}";
            args.AddRange(new[]
            {
                "-filter_complex", filter,
                "-map", "[v]"
            });
        }
        else
        {
            args.AddRange(new[] { "-map", "0:v:0" });
            var vfParts = new List<string>(3);
            if (options.Deinterlace) vfParts.Add("bwdif=0:-1:1");
            if (burnOcrSubtitle)
            {
                string escapedSrt = DvdMpeg2Encoder.EscapeSubtitleFilterPath(ocrSrtPath!);
                vfParts.Add($"subtitles='{escapedSrt}'");
            }
            if (darFilter is not null) vfParts.Add(darFilter);
            if (vfParts.Count > 0)
            {
                args.AddRange(new[] { "-vf", string.Join(",", vfParts) });
            }
        }

        if (aspectArg is not null)
        {
            args.AddRange(new[] { "-aspect", aspectArg });
        }

        DvdAudioTrack? selectedAudio = null;
        if (info.AudioTracks.Count > 0)
        {
            int audioOrdinal = Math.Clamp(options.AudioOrdinal, 0, info.AudioTracks.Count - 1);
            selectedAudio = info.AudioTracks[audioOrdinal];
            args.AddRange(new[] { "-map", ResolveAudioMapSpecifier(selectedAudio, audioOrdinal, useMpegStreamIdMapping) });
        }
        else
        {
            args.Add("-an");
        }

        if (selectableOcrSubtitle)
        {
            args.AddRange(new[] { "-map", "1:s:0" });
        }

        string encoder = !string.IsNullOrWhiteSpace(videoEncoderOverride)
            ? videoEncoderOverride
            : ResolveVideoEncoder(options.Encoder);

        AppendVideoEncoderArgs(args, encoder, options);

        if (selectedAudio is not null)
        {
            bool keepSurround = !options.StereoDownmix && selectedAudio.Channels > 2;
            string audioBitrate = keepSurround ? "384k" : "192k";
            args.AddRange(new[]
            {
                "-c:a", "aac",
                "-b:a", audioBitrate
            });
            if (options.StereoDownmix)
                args.AddRange(new[] { "-ac", "2" });
            if (!string.IsNullOrWhiteSpace(selectedAudio.Language))
                args.AddRange(new[] { "-metadata:s:a:0", $"language={selectedAudio.Language.Trim()}" });
        }

        if (selectableOcrSubtitle)
        {
            args.AddRange(new[] { "-c:s", "mov_text" });
            if (!string.IsNullOrWhiteSpace(selectedSubtitle?.Language))
            {
                args.AddRange(new[] { "-metadata:s:s:0", $"language={selectedSubtitle.Language.Trim()}" });
            }
        }

        args.AddRange(new[] { "-movflags", "+faststart", "-progress", "pipe:1", "-nostats" });

        if (options.MaxDuration is TimeSpan max && max > TimeSpan.Zero)
            args.AddRange(new[] { "-t", max.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture) });

        args.Add(destination);
        return args;
    }

    internal static string FormatUnfinalizedReadSummary(UnfinalizedDvdReadResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        double mb = result.BytesWritten / (1024.0 * 1024.0);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"Unfinalized DVD read summary: {result.SectorsWritten:N0} MPEG-2 sectors ({mb:0.1} MB, LBA {result.StartSector:N0}..{result.EndSector:N0}), {result.SkippedUnreadableSectors:N0} unreadable sector(s) skipped in {result.Elapsed:hh\\:mm\\:ss}.");
    }

    internal static string FormatDvdWalkSummary(DvdWalkResult result, int? chapterNumber = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        double mb = result.BytesWritten / (1024.0 * 1024.0);
        string scope = chapterNumber is > 0
            ? $"Title {result.TitleNumber}, Ch {chapterNumber.Value}"
            : $"Title {result.TitleNumber}";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"DVD read summary ({scope}): {result.BlocksWritten:N0} blocks ({mb:0.1} MB), {result.BadSectorCount:N0} bad sector(s), {result.SkippedPrograms} skipped program(s) in {result.Elapsed:hh\\:mm\\:ss}.");
    }

    internal static string ResolveAudioMapSpecifier(
        DvdAudioTrack selectedAudio,
        int audioOrdinal,
        bool useMpegStreamIdMapping) =>
        useMpegStreamIdMapping && selectedAudio.StreamId is int streamId and > 0
            ? $"0:i:0x{streamId:X}"
            : $"0:a:{audioOrdinal}";

    internal static IReadOnlyList<string> BuildConcatManifestLines(
        IReadOnlyList<string> chapterPaths,
        int? videoStreamId,
        int? audioStreamId)
    {
        var lines = new List<string>(chapterPaths.Count + 5);
        if (audioStreamId is int audId and > 0)
        {
            int vidId = videoStreamId is > 0 ? videoStreamId.Value : 0x1E0;
            lines.Add("ffconcat version 1.0");
            lines.Add("stream");
            lines.Add($"exact_stream_id 0x{vidId:X}");
            lines.Add("stream");
            lines.Add($"exact_stream_id 0x{audId:X}");
        }

        foreach (string chapterPath in chapterPaths)
        {
            string escaped = chapterPath.Replace("'", "'\\''");
            lines.Add($"file '{escaped}'");
        }

        return lines;
    }

    private static void AppendVideoEncoderArgs(List<string> args, string encoder, DvdMp4Options options)
    {
        string crf = Math.Clamp(options.Crf, 0, 51).ToString(CultureInfo.InvariantCulture);
        switch (encoder)
        {
            case "h264_nvenc":
                args.AddRange(new[]
                {
                    "-c:v", "h264_nvenc",
                    "-preset", "p5",
                    "-rc", "vbr",
                    "-cq", crf,
                    "-b:v", "0",
                    "-pix_fmt", "yuv420p"
                });
                break;

            case "h264_qsv":
                args.AddRange(new[]
                {
                    "-c:v", "h264_qsv",
                    "-global_quality", crf,
                    "-pix_fmt", "yuv420p"
                });
                break;

            case "h264_amf":
                args.AddRange(new[]
                {
                    "-c:v", "h264_amf",
                    "-rc", "cqp",
                    "-qp_i", crf,
                    "-qp_p", crf,
                    "-pix_fmt", "yuv420p"
                });
                break;

            case "h264_mf":
            {
                int quality = options.Crf <= 19 ? 85 : options.Crf <= 22 ? 75 : 65;
                args.AddRange(new[]
                {
                    "-c:v", "h264_mf",
                    "-rate_control", "quality",
                    "-quality", quality.ToString(CultureInfo.InvariantCulture),
                    "-pix_fmt", "yuv420p"
                });
                break;
            }

            default:
                args.AddRange(new[]
                {
                    "-c:v", "libx264",
                    "-preset", options.Preset,
                    "-crf", crf,
                    "-pix_fmt", "yuv420p"
                });
                break;
        }
    }

    public static async Task ConvertAsync(
        string source,
        string destination,
        DvdVideoInfo info,
        DvdMp4Options options,
        IProgress<DvdMp4Progress>? progress = null,
        CancellationToken ct = default)
    {
        ValidateSource(source);
        string ffmpeg = FindFfmpeg() ?? throw new InvalidOperationException(InstallHint);

        if (string.IsNullOrWhiteSpace(destination))
            throw new InvalidOperationException("Select an output MP4 file.");

        string normalizedSource = NormalizeSource(source);
        if (TryExtractDriveLetter(normalizedSource, out char sourceDriveLetter))
        {
            CDBurner10.Core.Native.ScsiOpticalDevice.TrySetReadSpeed(
                sourceDriveLetter.ToString(),
                options.ReadSpeedKBps,
                excludeSingleLayerDvdCap: info.IsUnfinalizedRaw);
        }

        if (string.Equals(
                Path.GetFullPath(normalizedSource),
                Path.GetFullPath(destination),
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The output MP4 must be different from the source DVD.");
        }

        string? directory = Path.GetDirectoryName(destination);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);

        string? tempWalkedMpg = null;
        string? tempMultiPgcDir = null;
        string? tempOcrWorkspace = null;
        string? ocrSrtPath = null;
        List<string>? multiPgcChapterMpgs = null;
        List<TimeSpan>? multiPgcChapterDurations = null;
        string inputForFfmpeg = normalizedSource;
        bool isConcatDemuxer = false;
        bool isPreWalked = info.IsPreWalkedStream ||
                           (!TryExtractDriveLetter(normalizedSource, out _) && IsMpegStreamFile(normalizedSource));
        char rawDriveLetter = '\0';
        bool isPipedUnfinalized = info.IsUnfinalizedRaw && TryExtractDriveLetter(normalizedSource, out rawDriveLetter);

        DvdSubtitleTrack? selectedSubtitle = options.SubtitleOrdinal is int subIdx &&
                                             subIdx >= 0 && subIdx < info.SubtitleTracks.Count
            ? info.SubtitleTracks[subIdx]
            : null;

        bool needsVobSubOcr = selectedSubtitle is not null &&
                              string.Equals(selectedSubtitle.Codec, "dvd_subtitle", StringComparison.OrdinalIgnoreCase);

        var multiPgcPlayableChapters = info.IsMultiPgcTitle && info.Chapters.Count > 1
            ? DvdNavigationWalker.GetPlayableChapters(new DvdTitleInfo(
                info.TitleNumber, info.Chapters.Count, info.Duration, info.AngleCount, 0, true, info.Chapters))
            : [];

        bool isMultiPgcAllChapters = !isPipedUnfinalized &&
                                     !isPreWalked &&
                                     options.ChapterNumber <= 0 &&
                                     options.ChapterMode == DvdChapterMode.AllChapters &&
                                     multiPgcPlayableChapters.Count > 1;

        bool needsWalk = !isPipedUnfinalized && !isPreWalked && (isMultiPgcAllChapters || info.UseNavigatedWalker || needsVobSubOcr);

        bool isPipedOpticalWalk = options.UseReadBufferPipe &&
                                  TryExtractDriveLetter(normalizedSource, out _) &&
                                  !isPipedUnfinalized &&
                                  !isPreWalked &&
                                  !needsWalk &&
                                  DvdNavigationWalker.IsAvailable;
        bool isPipedToFfmpeg = isPipedUnfinalized || isPipedOpticalWalk;

        // Staged progress ranges:
        // - Walk + OCR + Encode: Walk 0..35%, OCR 35..60%, Encode 60..100%
        // - Walk + Encode:       Walk 0..50%, Encode 50..100%
        // - OCR + Encode:        OCR  0..30%, Encode 30..100%
        // - Encode only:         Encode 0..100%
        int encodeStartPercent = (needsWalk, needsVobSubOcr) switch
        {
            (true, true) => 60,
            (true, false) => 50,
            (false, true) => 30,
            (false, false) => 0
        };

        string? preflightOcrLang = null;
        try
        {
            if (needsVobSubOcr)
            {
                if (isPipedUnfinalized)
                {
                    throw new InvalidOperationException(
                        "DVD subtitle OCR is not supported for raw unfinalized DVD sector streams.");
                }

                if (selectedSubtitle!.StreamId is null && FindFfprobe() is null)
                {
                    throw new InvalidOperationException(
                        "Selected DVD subtitle stream does not expose a DVD subpicture StreamId.");
                }

                preflightOcrLang = !string.IsNullOrWhiteSpace(options.SubtitleOcrLanguage)
                    ? options.SubtitleOcrLanguage.Trim()
                    : DvdSubtitleOcr.MapIsoLanguageToTesseract(selectedSubtitle!.Language);
                DvdSubtitleOcr.PreflightOcr(preflightOcrLang, options.TessdataPath);

                tempOcrWorkspace = Path.Combine(Path.GetTempPath(), $"cdburner10_ocr_{Guid.NewGuid():N}");
                Directory.CreateDirectory(tempOcrWorkspace);
            }

            if (isMultiPgcAllChapters)
            {
                if (!DvdNavigationWalker.IsAvailable)
                {
                    throw new InvalidOperationException(
                        "libdvdnav is required to extract multi-PGC DVD titles across chapters.");
                }

                int walkMaxPercent = needsVobSubOcr ? 35 : 50;
                tempMultiPgcDir = Path.Combine(Path.GetTempPath(), $"cdburner10_multipgc_{Guid.NewGuid():N}");
                Directory.CreateDirectory(tempMultiPgcDir);

                multiPgcChapterMpgs = new List<string>(multiPgcPlayableChapters.Count);
                multiPgcChapterDurations = new List<TimeSpan>(multiPgcPlayableChapters.Count);

                DvdAudioTrack? concatSelectedAudio = info.AudioTracks.Count > 0
                    ? info.AudioTracks[Math.Clamp(options.AudioOrdinal, 0, info.AudioTracks.Count - 1)]
                    : null;
                int? concatAudioStreamId = concatSelectedAudio?.StreamId is int sid and > 0 ? sid : null;

                int walkTitle = options.TitleNumber > 0 ? options.TitleNumber : info.TitleNumber;
                string? selectedAudioLang = concatSelectedAudio?.Language;

                var walkWatch = Stopwatch.StartNew();

                for (int cIdx = 0; cIdx < multiPgcPlayableChapters.Count; cIdx++)
                {
                    ct.ThrowIfCancellationRequested();
                    var ch = multiPgcPlayableChapters[cIdx];
                    string chMpgPath = Path.Combine(tempMultiPgcDir, $"ch_{ch.ChapterNumber:D3}.mpg");
                    int localIdx = cIdx;

                    var chWalkProgress = new Progress<BurnProgress>(bp =>
                    {
                        double overallFrac = (localIdx + Math.Clamp(bp.Percent, 0, 100) / 100.0) / multiPgcPlayableChapters.Count;
                        int mapped = Math.Clamp((int)Math.Round(overallFrac * walkMaxPercent), 0, walkMaxPercent);
                        progress?.Report(new DvdMp4Progress(
                            mapped,
                            0,
                            0,
                            bp.TimeRemaining,
                            $"Reading multi-PGC chapter {localIdx + 1}/{multiPgcPlayableChapters.Count} (Ch {ch.ChapterNumber})... {bp.Percent}%",
                            ReadBufferPercent: bp.BufferPercent,
                            ReadSpeedKBps: bp.ReadSpeedKBps));
                    });

                    var walkOpts = new DvdWalkOptions
                    {
                        IgnoreBadBlocks = true,
                        NumberOfReadRetries = 2,
                        EnableAdaptiveSkip = true,
                        TargetAngle = options.AngleNumber,
                        TargetChapter = ch.ChapterNumber,
                        PreferredLanguage = selectedAudioLang
                    };

                    var chWalkResult = await Task.Run(() =>
                            DvdNavigationWalker.WalkTitleToFile(normalizedSource, chMpgPath, walkTitle, chWalkProgress,
                                ct, walkOpts),
                        ct);
                    progress?.Report(new DvdMp4Progress(
                        -1, 0, 0, TimeSpan.Zero, string.Empty,
                        LogLine: FormatDvdWalkSummary(chWalkResult, ch.ChapterNumber)));

                    if (File.Exists(chMpgPath) && new FileInfo(chMpgPath).Length > 0)
                    {
                        multiPgcChapterMpgs.Add(chMpgPath);
                        multiPgcChapterDurations.Add(ch.Duration);
                    }
                }

                if (multiPgcChapterMpgs.Count == 0)
                    throw new InvalidOperationException("No readable chapters were extracted from this multi-PGC DVD title.");

                var concatLines = BuildConcatManifestLines(
                    multiPgcChapterMpgs,
                    info.VideoStreamId,
                    concatAudioStreamId);
                string concatPath = Path.Combine(tempMultiPgcDir, "concat.txt");
                await File.WriteAllLinesAsync(concatPath, concatLines, System.Text.Encoding.ASCII, ct);

                inputForFfmpeg = concatPath;
                isConcatDemuxer = true;
            }
            else if (needsWalk)
            {
                if (!DvdNavigationWalker.IsAvailable)
                {
                    throw new InvalidOperationException(
                        "libdvdnav is required to extract DVD subtitle streams from this source.");
                }

                int walkMaxPercent = needsVobSubOcr ? 35 : 50;
                tempWalkedMpg = tempOcrWorkspace is not null
                    ? Path.Combine(tempOcrWorkspace, "title.mpg")
                    : Path.Combine(Path.GetTempPath(), $"cdburner10_dvdnav_{Guid.NewGuid():N}.mpg");

                var walkProgress = new Progress<BurnProgress>(bp =>
                {
                    int mapped = Math.Clamp(bp.Percent * walkMaxPercent / 100, 0, walkMaxPercent);
                    progress?.Report(new DvdMp4Progress(
                        mapped,
                        0,
                        0,
                        bp.TimeRemaining,
                        bp.Message ?? $"Reading DVD via libdvdnav... {bp.Percent}%",
                        ReadBufferPercent: bp.BufferPercent,
                        ReadSpeedKBps: bp.ReadSpeedKBps));
                });

                int walkTitle = options.TitleNumber > 0 ? options.TitleNumber : info.TitleNumber;
                string? selectedAudioLang = options.AudioOrdinal >= 0 && options.AudioOrdinal < info.AudioTracks.Count
                    ? info.AudioTracks[options.AudioOrdinal].Language
                    : null;
                var walkOpts = new DvdWalkOptions
                {
                    IgnoreBadBlocks = true,
                    NumberOfReadRetries = 2,
                    EnableAdaptiveSkip = true,
                    TargetAngle = options.AngleNumber,
                    TargetChapter = Math.Max(0, options.ChapterNumber),
                    PreferredLanguage = selectedAudioLang
                };
                var walkResult = await Task.Run(() =>
                        DvdNavigationWalker.WalkTitleToFile(normalizedSource, tempWalkedMpg, walkTitle, walkProgress,
                            ct, walkOpts),
                    ct);
                progress?.Report(new DvdMp4Progress(
                    -1, 0, 0, TimeSpan.Zero, string.Empty,
                    LogLine: FormatDvdWalkSummary(walkResult)));

                inputForFfmpeg = tempWalkedMpg;
                isPreWalked = true;
            }

            if (needsVobSubOcr)
            {
                int? targetStreamId = selectedSubtitle!.StreamId;
                string ocrProbeInput = multiPgcChapterMpgs is { Count: > 0 } ? multiPgcChapterMpgs[0] : inputForFfmpeg;
                if (targetStreamId is null)
                    targetStreamId = await ProbeMpegSubtitleStreamIdAsync(ocrProbeInput, selectedSubtitle, ct);

                if (targetStreamId is null)
                {
                    throw new InvalidOperationException(
                        "Selected DVD subtitle stream does not expose a DVD subpicture StreamId.");
                }

                int ocrStart = needsWalk ? 35 : 0;
                int ocrEnd = Math.Max(ocrStart + 1, encodeStartPercent - 1);
                string ocrLang = preflightOcrLang ?? (!string.IsNullOrWhiteSpace(options.SubtitleOcrLanguage)
                    ? options.SubtitleOcrLanguage.Trim()
                    : DvdSubtitleOcr.MapIsoLanguageToTesseract(selectedSubtitle!.Language));

                Task<int?> ResolveAlternateStreamIdAsync(string mpgInput, int failedId, IReadOnlyList<int> foundIds) =>
                    ProbeMpegSubtitleStreamIdAsync(
                        mpgInput, selectedSubtitle, ct, excludeStreamId: failedId, allowedStreamIds: foundIds);

                string candidateSrt = Path.Combine(tempOcrWorkspace!, "subtitles.srt");
                if (multiPgcChapterMpgs is { Count: > 0 } && multiPgcChapterDurations is not null)
                {
                    var mergedSrt = new System.Text.StringBuilder();
                    int nextCueIndex = 1;
                    TimeSpan offset = TimeSpan.Zero;
                    for (int mIdx = 0; mIdx < multiPgcChapterMpgs.Count; mIdx++)
                    {
                        ct.ThrowIfCancellationRequested();
                        int localMIdx = mIdx;
                        string chapterMpg = multiPgcChapterMpgs[mIdx];
                        string partSrt = Path.Combine(tempOcrWorkspace!, $"sub_ch_{mIdx:D3}.srt");
                        var partOcrProgress = new Progress<(int Current, int Total, TimeSpan Remaining)>(p =>
                        {
                            double innerFrac = p.Total > 0 ? (double)p.Current / p.Total : 0;
                            double totalFrac = (localMIdx + innerFrac) / multiPgcChapterMpgs.Count;
                            int mapped = Math.Clamp(ocrStart + (int)Math.Round(totalFrac * (ocrEnd - ocrStart)), ocrStart, ocrEnd);
                            progress?.Report(new DvdMp4Progress(
                                mapped,
                                0,
                                0,
                                p.Remaining,
                                $"Recognizing DVD subtitles ({ocrLang}, ch {localMIdx + 1}/{multiPgcChapterMpgs.Count})..."));
                        });
                        await DvdSubtitleOcr.ExtractAndOcrToSrtAsync(
                            chapterMpg,
                            targetStreamId.Value,
                            partSrt,
                            ocrLang,
                            options.TessdataPath,
                            partOcrProgress,
                            ct,
                            foundIds => ResolveAlternateStreamIdAsync(chapterMpg, targetStreamId.Value, foundIds));
                        if (File.Exists(partSrt))
                            nextCueIndex = AppendShiftedSrtCues(await File.ReadAllTextAsync(partSrt, ct), offset, nextCueIndex, mergedSrt);
                        offset += multiPgcChapterDurations[mIdx];
                    }
                    await File.WriteAllTextAsync(candidateSrt, mergedSrt.ToString(), new System.Text.UTF8Encoding(false), ct);
                    ocrSrtPath = candidateSrt;
                }
                else
                {
                    var ocrProgress = new Progress<(int Current, int Total, TimeSpan Remaining)>(p =>
                    {
                        double frac = p.Total > 0 ? (double)p.Current / p.Total : 0;
                        int mapped = Math.Clamp(ocrStart + (int)Math.Round(frac * (ocrEnd - ocrStart)), ocrStart, ocrEnd);
                        progress?.Report(new DvdMp4Progress(
                            mapped,
                            0,
                            0,
                            p.Remaining,
                            $"Recognizing DVD subtitles ({ocrLang})... {p.Current}/{p.Total}"));
                    });

                    progress?.Report(new DvdMp4Progress(
                        ocrStart,
                        0,
                        0,
                        TimeSpan.Zero,
                        $"Recognizing DVD subtitles ({ocrLang})..."));

                    ocrSrtPath = await DvdSubtitleOcr.ExtractAndOcrToSrtAsync(
                        inputForFfmpeg,
                        targetStreamId.Value,
                        candidateSrt,
                        ocrLang,
                        options.TessdataPath,
                        ocrProgress,
                        ct,
                        foundIds => ResolveAlternateStreamIdAsync(inputForFfmpeg, targetStreamId.Value, foundIds));
                }
            }

            DvdVideoInfo infoForArgs = info;
            DvdMp4Options optionsForArgs = options;
            if (isConcatDemuxer && info.AudioTracks.Count > 0)
            {
                DvdAudioTrack concatAudio = info.AudioTracks[Math.Clamp(options.AudioOrdinal, 0, info.AudioTracks.Count - 1)];
                if (concatAudio.StreamId is > 0)
                {
                    // BuildConcatManifestLines pins exactly one video and one audio stream via exact_stream_id,
                    // so ffmpeg sees the selected track at concat ordinal 0:a:0.
                    infoForArgs = info with { AudioTracks = [concatAudio] };
                    optionsForArgs = options with { AudioOrdinal = 0 };
                }
            }

            var args = BuildFfmpegArguments(
                inputForFfmpeg,
                destination,
                infoForArgs,
                optionsForArgs,
                isPreWalkedMpegStream: isPreWalked,
                isPipedMpegStream: isPipedToFfmpeg,
                ocrSrtPath: ocrSrtPath,
                isConcatDemuxer: isConcatDemuxer);

            var startInfo = new ProcessStartInfo
            {
                FileName = ffmpeg,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = isPipedToFfmpeg,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var arg in args) startInfo.ArgumentList.Add(arg);

            using var process = new Process { StartInfo = startInfo };
            var errors = new ConcurrentQueue<string>();
            TimeSpan chapterDuration = options.ChapterNumber > 0
                ? (info.Chapters.FirstOrDefault(c => c.ChapterNumber == options.ChapterNumber)?.Duration ?? TimeSpan.Zero)
                : TimeSpan.Zero;
            double effectiveDurationMs = chapterDuration > TimeSpan.Zero
                ? chapterDuration.TotalMilliseconds
                : info.Duration.TotalMilliseconds;
            if (options.MaxDuration is TimeSpan maxDur && maxDur > TimeSpan.Zero)
            {
                effectiveDurationMs = effectiveDurationMs > 0
                    ? Math.Min(effectiveDurationMs, maxDur.TotalMilliseconds)
                    : maxDur.TotalMilliseconds;
            }

            var totalMs = Math.Max(1, effectiveDurationMs);

            try
            {
                process.Start();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Could not start ffmpeg: {ex.Message}", ex);
            }

            using CancellationTokenRegistration registration = ct.Register(() => TryKill(process));

            double latestSpeed = 0, latestFps = 0;
            int latestDisplayPercent = 0;
            long latestRemainingMs = 0;
            string latestStatusMessage = "Converting to MP4...";
            BufferedRipStream? activePipeBuffer = null;

            Task pipeFeeder = Task.CompletedTask;
            if (isPipedToFfmpeg)
            {
                pipeFeeder = Task.Run(() =>
                {
                    using var bufferedPipe = new BufferedRipStream(
                        process.StandardInput.BaseStream,
                        BufferedRipStream.DefaultPipeBufferCapacityBytes,
                        resumeThresholdRatio: 0.75,
                        leaveOpen: true,
                        ct: ct);
                    Volatile.Write(ref activePipeBuffer, bufferedPipe);

                    var rawProgress = new Progress<BurnProgress>(bp =>
                    {
                        if (isPipedUnfinalized)
                        {
                            progress?.Report(new DvdMp4Progress(
                                Math.Clamp(bp.Percent, 0, 99),
                                Volatile.Read(ref latestSpeed),
                                Volatile.Read(ref latestFps),
                                bp.TimeRemaining,
                                bp.Message ?? $"Recovering & converting unfinalized DVD... {bp.Percent}%",
                                ReadBufferPercent: bp.BufferPercent));
                        }
                        else
                        {
                            // Keep UI Drive Read Buffer % fresh even when ffmpeg pauses emitting -progress lines.
                            int curPct = Volatile.Read(ref latestDisplayPercent);
                            long remMs = Volatile.Read(ref latestRemainingMs);
                            string msg = Volatile.Read(ref latestStatusMessage);
                            progress?.Report(new DvdMp4Progress(
                                curPct,
                                Volatile.Read(ref latestSpeed),
                                Volatile.Read(ref latestFps),
                                remMs > 0 ? TimeSpan.FromMilliseconds(remMs) : TimeSpan.Zero,
                                msg,
                                ReadBufferPercent: bp.BufferPercent));
                        }
                    });

                    try
                    {
                        if (isPipedUnfinalized)
                        {
                            string dl = rawDriveLetter.ToString();
                            var scan = info.UnfinalizedScan;
                            UnfinalizedDvdReadResult readResult = UnfinalizedDvdReader.ReadToStream(dl, bufferedPipe, scan, rawProgress, ct);
                            progress?.Report(new DvdMp4Progress(
                                -1, 0, 0, TimeSpan.Zero, string.Empty,
                                LogLine: FormatUnfinalizedReadSummary(readResult)));
                        }
                        else
                        {
                            int walkTitle = options.TitleNumber > 0 ? options.TitleNumber : info.TitleNumber;
                            string? selectedAudioLang = options.AudioOrdinal >= 0 && options.AudioOrdinal < info.AudioTracks.Count
                                ? info.AudioTracks[options.AudioOrdinal].Language
                                : null;
                            var walkOpts = new DvdWalkOptions
                            {
                                IgnoreBadBlocks = true,
                                NumberOfReadRetries = 2,
                                EnableAdaptiveSkip = true,
                                TargetAngle = options.AngleNumber,
                                TargetChapter = Math.Max(0, options.ChapterNumber),
                                PreferredLanguage = selectedAudioLang
                            };
                            DvdWalkResult walkResult = DvdNavigationWalker.WalkTitleToStream(normalizedSource, bufferedPipe, walkTitle, rawProgress, ct, walkOpts);
                            progress?.Report(new DvdMp4Progress(
                                -1, 0, 0, TimeSpan.Zero, string.Empty,
                                LogLine: FormatDvdWalkSummary(walkResult)));
                        }

                        bufferedPipe.Complete();
                    }
                    catch (IOException)
                    {
                        // Pipe closed early (e.g. MaxDuration reached or ffmpeg exited).
                    }
                    catch (OperationCanceledException)
                    {
                        // Cancelled by user.
                    }
                    finally
                    {
                        Volatile.Write(ref activePipeBuffer, null);
                        try
                        {
                            process.StandardInput.Close();
                        }
                        catch
                        {
                        }
                    }
                });
            }

            var errorReader = Task.Run(async () =>
            {
                try
                {
                    while (await process.StandardError.ReadLineAsync() is { } line)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        errors.Enqueue(line);
                        while (errors.Count > 40 && errors.TryDequeue(out _))
                        {
                        }

                        progress?.Report(new DvdMp4Progress(-1, 0, 0, TimeSpan.Zero, string.Empty, line));
                    }
                }
                catch
                {
                    // The stream closes when ffmpeg is cancelled or exits.
                }
            });

            var progressReader = Task.Run(async () =>
            {
                try
                {
                    double speed = 0, fps = 0;
                    while (await process.StandardOutput.ReadLineAsync() is { } line)
                    {
                        int separator = line.IndexOf('=');
                        if (separator <= 0) continue;
                        string key = line[..separator];
                        string value = line[(separator + 1)..];

                        if (key is "speed" && value.EndsWith('x') &&
                            double.TryParse(value[..^1], NumberStyles.Float, CultureInfo.InvariantCulture,
                                out var parsedSpeed))
                        {
                            speed = parsedSpeed;
                            Volatile.Write(ref latestSpeed, parsedSpeed);
                        }
                        else if (key is "fps" &&
                                 double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture,
                                     out var parsedFps))
                        {
                            fps = parsedFps;
                            Volatile.Write(ref latestFps, parsedFps);
                        }
                        else if (!isPipedUnfinalized &&
                                 key is "out_time_us" or "out_time_ms" &&
                                 long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture,
                                     out var micros))
                        {
                            double rawPercent = Math.Clamp(micros / (totalMs * 1000.0) * 100.0, 0, 100);
                            int displayPercent = encodeStartPercent > 0
                                ? (int)Math.Clamp(encodeStartPercent + rawPercent * (100.0 - encodeStartPercent) / 100.0, encodeStartPercent, 100)
                                : (int)rawPercent;
                            double remainingSeconds = speed > 0
                                ? Math.Max(0, (totalMs - micros / 1000.0) / 1000.0 / speed)
                                : 0;
                            string msg = $"Converting to MP4... {displayPercent}%";
                            Volatile.Write(ref latestDisplayPercent, displayPercent);
                            Volatile.Write(ref latestRemainingMs, (long)(remainingSeconds * 1000.0));
                            Volatile.Write(ref latestStatusMessage, msg);
                            int readBufPct = Volatile.Read(ref activePipeBuffer)?.BufferPercent ?? -1;
                            progress?.Report(new DvdMp4Progress(
                                displayPercent,
                                speed,
                                fps,
                                TimeSpan.FromSeconds(remainingSeconds),
                                msg,
                                ReadBufferPercent: readBufPct));
                        }
                    }
                }
                catch
                {
                    // The stream closes when ffmpeg is cancelled or exits.
                }
            });

            try
            {
                await process.WaitForExitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                await Task.WhenAll(pipeFeeder, errorReader, progressReader);
                TryDelete(destination);
                throw;
            }

            await Task.WhenAll(pipeFeeder, errorReader, progressReader);

            if (ct.IsCancellationRequested)
            {
                TryDelete(destination);
                throw new OperationCanceledException(ct);
            }

            if (process.ExitCode != 0)
            {
                TryDelete(destination);
                string message = errors.IsEmpty
                    ? $"ffmpeg exited with code {process.ExitCode}."
                    : string.Join(Environment.NewLine, errors);
                throw new InvalidOperationException($"MP4 conversion failed:{Environment.NewLine}{message}");
            }
        }
        finally
        {
            if (!string.IsNullOrEmpty(tempWalkedMpg))
                TryDelete(tempWalkedMpg);

            if (!string.IsNullOrEmpty(tempMultiPgcDir))
                TryDeleteDirectory(tempMultiPgcDir);

            if (!string.IsNullOrEmpty(tempOcrWorkspace))
                TryDeleteDirectory(tempOcrWorkspace);
        }
    }

    /// <summary>
    /// Converts a DVD title supporting either single-file output (<see cref="DvdChapterMode.AllChapters"/> or
    /// explicit <see cref="DvdMp4Options.ChapterNumber"/>) or per-chapter split files (<see cref="DvdChapterMode.EachChapterSeparately"/>).
    /// Returns every MP4 file path created.
    /// </summary>
    public static async Task<IReadOnlyList<string>> ConvertChaptersAsync(
        string source,
        string destination,
        DvdVideoInfo info,
        DvdMp4Options options,
        IProgress<DvdMp4Progress>? progress = null,
        CancellationToken ct = default)
    {
        if (options.ChapterNumber > 0 || options.ChapterMode != DvdChapterMode.EachChapterSeparately)
        {
            await ConvertAsync(source, destination, info, options, progress, ct).ConfigureAwait(false);
            return [destination];
        }

        var playableChapters = info.Chapters.Count > 0
            ? DvdNavigationWalker.GetPlayableChapters(new DvdTitleInfo(
                info.TitleNumber, info.Chapters.Count, info.Duration, info.AngleCount, 0, info.IsMultiPgcTitle, info.Chapters))
            : [];

        if (playableChapters.Count <= 1)
        {
            await ConvertAsync(source, destination, info, options with { ChapterMode = DvdChapterMode.AllChapters }, progress, ct)
                .ConfigureAwait(false);
            return [destination];
        }

        var outputs = new List<string>(playableChapters.Count);
        int maxChapterNum = playableChapters.Max(c => c.ChapterNumber);
        var batchWatch = Stopwatch.StartNew();

        for (int i = 0; i < playableChapters.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var ch = playableChapters[i];
            string chDest = DvdNavigationWalker.BuildChapterOutputPath(destination, ch.ChapterNumber, maxChapterNum);
            int localIdx = i;

            var chProgress = new Progress<DvdMp4Progress>(p =>
            {
                if (p.Percent < 0)
                {
                    if (!string.IsNullOrWhiteSpace(p.LogLine))
                        progress?.Report(p);
                    return;
                }

                double frac = (localIdx + Math.Clamp(p.Percent, 0, 100) / 100.0) / playableChapters.Count;
                int mappedPct = Math.Clamp((int)Math.Round(frac * 100.0), 0, localIdx == playableChapters.Count - 1 ? 100 : 99);
                TimeSpan rem = frac >= 0.01 && batchWatch.Elapsed.TotalSeconds > 0.5
                    ? TimeSpan.FromSeconds(batchWatch.Elapsed.TotalSeconds * (1.0 - frac) / frac)
                    : p.TimeRemaining;
                string msg = $"Chapter {localIdx + 1}/{playableChapters.Count} (Ch {ch.ChapterNumber}): {p.Message}";
                progress?.Report(new DvdMp4Progress(mappedPct, p.Speed, p.Fps, rem, msg, p.LogLine, p.ReadBufferPercent));
            });

            progress?.Report(new DvdMp4Progress(
                Math.Clamp(localIdx * 100 / playableChapters.Count, 0, 99),
                0,
                0,
                TimeSpan.Zero,
                $"Starting chapter {localIdx + 1}/{playableChapters.Count}...",
                $"Converting Chapter {ch.ChapterNumber} → '{Path.GetFileName(chDest)}'..."));

            var chOptions = options with
            {
                ChapterNumber = ch.ChapterNumber,
                ChapterMode = DvdChapterMode.AllChapters
            };
            await ConvertAsync(source, chDest, info, chOptions, chProgress, ct).ConfigureAwait(false);
            outputs.Add(chDest);
        }

        return outputs;
    }

    internal static int AppendShiftedSrtCues(
        string srtContent,
        TimeSpan offset,
        int startingIndex,
        System.Text.StringBuilder target)
    {
        if (string.IsNullOrWhiteSpace(srtContent))
            return startingIndex;

        var blocks = srtContent.Replace("\r\n", "\n").Split(["\n\n"], StringSplitOptions.RemoveEmptyEntries);
        int index = startingIndex;
        foreach (string block in blocks)
        {
            var lines = block.Split('\n');
            int arrowLine = Array.FindIndex(lines, l => l.Contains("-->", StringComparison.Ordinal));
            if (arrowLine < 0)
                continue;

            var parts = lines[arrowLine].Split("-->", StringSplitOptions.TrimEntries);
            if (parts.Length != 2 ||
                !TryParseSrtTimestamp(parts[0], out var start) ||
                !TryParseSrtTimestamp(parts[1], out var end))
            {
                continue;
            }

            target.AppendLine((index++).ToString(CultureInfo.InvariantCulture));
            target.AppendLine($"{FormatSrtTimestamp(start + offset)} --> {FormatSrtTimestamp(end + offset)}");
            for (int l = arrowLine + 1; l < lines.Length; l++)
                target.AppendLine(lines[l]);
            target.AppendLine();
        }

        return index;
    }

    private static bool TryParseSrtTimestamp(string text, out TimeSpan value)
    {
        value = TimeSpan.Zero;
        var norm = text.Trim().Replace(',', '.');
        return TimeSpan.TryParseExact(norm, @"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture, out value) ||
               TimeSpan.TryParse(norm, CultureInfo.InvariantCulture, out value);
    }

    private static string FormatSrtTimestamp(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero) ts = TimeSpan.Zero;
        return $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2},{ts.Milliseconds:D3}";
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunCaptureAsync(
        string fileName,
        IEnumerable<string> arguments,
        CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Could not start {Path.GetFileName(fileName)}: {ex.Message}", ex);
        }

        using CancellationTokenRegistration registration = ct.Register(() => TryKill(process));
        Task<string>? stdout = null;
        Task<string>? stderr = null;

        try
        {
            stdout = process.StandardOutput.ReadToEndAsync(ct);
            stderr = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            return (process.ExitCode, await stdout, await stderr);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            try
            {
                var pending = new[] { stdout, stderr }.Where(t => t is not null).ToArray();
                if (pending.Length > 0) await Task.WhenAll(pending!);
            }
            catch
            {
                // Streams close when the process is killed.
            }

            throw;
        }
        catch
        {
            TryKill(process);
            throw;
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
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
            File.Delete(path);
        }
        catch
        {
        }
    }

    public static string GetLanguageName(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return "Unknown language";

        return code.Trim().ToLowerInvariant() switch
        {
            "eng" or "en" => "English",
            "cze" or "ces" or "cs" => "Czech",
            "slo" or "slk" or "sk" => "Slovak",
            "ger" or "deu" or "de" => "German",
            "fre" or "fra" or "fr" => "French",
            "spa" or "es" => "Spanish",
            "ita" or "it" => "Italian",
            "pol" or "pl" => "Polish",
            "hun" or "hu" => "Hungarian",
            "rus" or "ru" => "Russian",
            "ukr" or "uk" => "Ukrainian",
            "jpn" or "ja" => "Japanese",
            "chi" or "zho" or "zh" => "Chinese",
            "kor" or "ko" => "Korean",
            "por" or "pt" => "Portuguese",
            "dut" or "nld" or "nl" => "Dutch",
            "swe" or "sv" => "Swedish",
            "nor" or "no" => "Norwegian",
            "dan" or "da" => "Danish",
            "fin" or "fi" => "Finnish",
            "gre" or "ell" or "el" => "Greek",
            "tur" or "tr" => "Turkish",
            "ara" or "ar" => "Arabic",
            "heb" or "he" => "Hebrew",
            "hin" or "hi" => "Hindi",
            _ => code.Trim().ToUpperInvariant()
        };
    }

    public static string GetChannelName(int channels) => channels switch
    {
        1 => "Mono",
        2 => "Stereo",
        6 => "5.1",
        8 => "7.1",
        > 0 => $"{channels} ch",
        _ => "Audio"
    };
}