using CDBurner10.Core.Burning;
using CDBurner10.Core.Dvd;
using CDBurner10.Core.Settings;

namespace CDBurner10.Core.BluRay;

/// <summary>
/// End-to-end pipeline that prepares MP4/MKV/TS/M2TS sources, muxes Blu-ray BDMV/ISO
/// structures using <c>tsMuxeR.exe</c> (<c>https://github.com/teaching-droid/tsMuxer</c>),
/// and saves a UDF 2.50 ISO or burns to BD-R / BD-R DL / BD-RE media.
/// </summary>
public sealed class BluRayFromFileAuthorer
{
    private readonly object _cancelLock = new();
    private CancellationTokenSource? _internalCts;
    private BluRayVideoBurner? _activeBurner;

    public Task BurnAsync(
        BluRayAuthoringOptions options,
        IProgress<BurnProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Drive is null)
            throw new InvalidOperationException("Target optical drive is required.");

        return ExecutePipelineAsync(options, outputIsoPath: null, progress, ct);
    }

    public Task SaveIsoAsync(
        BluRayAuthoringOptions options,
        string outputIsoPath,
        IProgress<BurnProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(outputIsoPath))
            throw new ArgumentException("Output ISO path is required.", nameof(outputIsoPath));

        return ExecutePipelineAsync(options, outputIsoPath, progress, ct);
    }

    public void Cancel()
    {
        CancellationTokenSource? cts;
        BluRayVideoBurner? burner;
        lock (_cancelLock)
        {
            cts = _internalCts;
            burner = _activeBurner;
        }

        try { cts?.Cancel(); } catch { }
        try { burner?.Cancel(); } catch { }
    }

    private async Task ExecutePipelineAsync(
        BluRayAuthoringOptions options,
        string? outputIsoPath,
        IProgress<BurnProgress>? progress,
        CancellationToken ct)
    {
        if (!TsMuxerService.IsAvailable)
            throw new InvalidOperationException(TsMuxerService.InstallHint);

        if (options.Sources is null || options.Sources.Count == 0)
            throw new InvalidOperationException("Add at least one video file to create a Video Blu-ray.");

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_cancelLock)
        {
            _internalCts = linkedCts;
            _activeBurner = null;
        }

        CancellationToken token = linkedCts.Token;
        string workDir = Path.Combine(
            SettingsService.Default.GetTempDirectory(),
            "BluRayAuthor",
            Guid.NewGuid().ToString("N"));

        try
        {
            progress?.Report(new BurnProgress(
                BurnPhase.Preparing,
                0,
                TotalTracks: options.Sources.Count,
                Message: "Analyzing source video files with tsMuxeR..."));

            var mediaInfos = new List<DvdMediaInfo>(options.Sources.Count);
            var tsInfos = new List<TsMuxerSourceInfo>(options.Sources.Count);
            TimeSpan totalDuration = TimeSpan.Zero;
            int maxAudioStreams = 1;

            for (int i = 0; i < options.Sources.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                DvdSourceVideo src = options.Sources[i];
                if (!File.Exists(src.FilePath))
                    throw new FileNotFoundException($"Source video file not found: '{src.FilePath}'.", src.FilePath);

                TsMuxerSourceInfo tsInfo = await TsMuxerService.ProbeSourceAsync(src.FilePath, token).ConfigureAwait(false);
                DvdMediaInfo mediaInfo = DvdVideoConverter.IsAvailable
                    ? await DvdMediaProber.ProbeAsync(src.FilePath, token).ConfigureAwait(false)
                    : BuildFallbackMediaInfo(tsInfo);

                tsInfos.Add(tsInfo);
                mediaInfos.Add(mediaInfo);

                TimeSpan dur = mediaInfo.Duration > TimeSpan.Zero ? mediaInfo.Duration : tsInfo.Duration;
                totalDuration += dur > TimeSpan.Zero ? dur : TimeSpan.FromSeconds(1);

                int audioCount = options.AudioSelection == DvdAudioSelection.AllTracks
                    ? Math.Clamp(tsInfo.Tracks.Count(t => t.Kind == "audio"), 1, 8)
                    : 1;
                if (audioCount > maxAudioStreams)
                    maxAudioStreams = audioCount;
            }

            int videoBitrateKbps = BluRayMediaProber.CalculateVideoBitrateKbps(
                totalDuration,
                options.TargetDisc,
                options.Quality,
                maxAudioStreams);

            string preparedDir = Path.Combine(workDir, "prepared");
            string bdmvDir = Path.Combine(workDir, "bdmv");
            Directory.CreateDirectory(preparedDir);

            // Step 1 (0..45%): Prepare non-compliant video/audio streams via FFmpeg where needed.
            var muxInputs = new List<(string MuxFilePath, TsMuxerSourceInfo MuxSourceInfo, TsMuxerSourceInfo OriginalTsInfo, DvdMediaInfo MediaInfo, DvdSourceVideo OriginalSource)>(options.Sources.Count);
            double totalSec = Math.Max(1.0, totalDuration.TotalSeconds);
            double completedSec = 0.0;

            for (int i = 0; i < options.Sources.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                DvdSourceVideo src = options.Sources[i];
                TsMuxerSourceInfo tsInfo = tsInfos[i];
                DvdMediaInfo mediaInfo = mediaInfos[i];
                TsMuxerTrackInfo? videoTrack = tsInfo.Tracks.FirstOrDefault(t => t.Kind == "video")
                    ?? throw new InvalidOperationException($"No video track found in '{Path.GetFileName(src.FilePath)}'.");

                bool canCopyVideo = BluRayMediaProber.CanMuxVideoDirectly(videoTrack, mediaInfo, options);
                bool needsAudioTranscode = BluRayMediaProber.NeedsAudioTranscode(tsInfo, options.AudioSelection);
                double titleSec = Math.Max(1.0, mediaInfo.Duration.TotalSeconds);
                int trackNo = i + 1;
                string titleName = Path.GetFileNameWithoutExtension(src.FilePath);

                if (canCopyVideo && !needsAudioTranscode)
                {
                    muxInputs.Add((src.FilePath, tsInfo, tsInfo, mediaInfo, src));
                    completedSec += titleSec;
                    continue;
                }

                if (!DvdVideoConverter.IsAvailable)
                {
                    throw new InvalidOperationException(
                        $"'{titleName}' requires audio or video conversion for Blu-ray compliance. {DvdVideoConverter.InstallHint}");
                }

                string preparedPath = Path.Combine(preparedDir, $"title_{trackNo:D2}.mkv");
                double baseSec = completedSec;
                var encProgress = new Progress<double>(frac =>
                {
                    double overall = (baseSec + Math.Clamp(frac, 0.0, 1.0) * titleSec) / totalSec;
                    int pct = (int)Math.Clamp(Math.Round(overall * 45.0), 0, 45);
                    progress?.Report(new BurnProgress(
                        BurnPhase.Converting,
                        pct,
                        CurrentTrack: trackNo,
                        TotalTracks: options.Sources.Count,
                        Message: $"Preparing Blu-ray title {trackNo}/{options.Sources.Count}: {titleName} ({(int)Math.Round(frac * 100)}%)"));
                });

                progress?.Report(new BurnProgress(
                    BurnPhase.Converting,
                    (int)Math.Clamp(Math.Round((completedSec / totalSec) * 45.0), 0, 45),
                    CurrentTrack: trackNo,
                    TotalTracks: options.Sources.Count,
                    Message: canCopyVideo
                        ? $"Converting audio to AC-3 for '{titleName}'..."
                        : $"Encoding '{titleName}' to Blu-ray H.264 + AC-3..."));

                await BluRayEncoder.PrepareTitleAsync(
                    src,
                    mediaInfo,
                    options,
                    videoBitrateKbps,
                    canCopyVideo,
                    preparedPath,
                    encProgress,
                    token).ConfigureAwait(false);

                TsMuxerSourceInfo preparedTsInfo = await TsMuxerService.ProbeSourceAsync(preparedPath, token).ConfigureAwait(false);
                DvdMediaInfo preparedMediaInfo = await DvdMediaProber.ProbeAsync(preparedPath, token).ConfigureAwait(false);
                muxInputs.Add((preparedPath, preparedTsInfo, tsInfo, preparedMediaInfo, src));
                completedSec += titleSec;
            }

            // Step 2 (45..80% or 45..100% if single-title SaveIso): Mux each title via tsMuxeR.
            bool singleTitleDirectIso = muxInputs.Count == 1 && outputIsoPath is not null;
            int muxRangeStart = 45;
            int muxRangeSpan = singleTitleDirectIso ? 55 : 35;

            for (int i = 0; i < muxInputs.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var item = muxInputs[i];
                var tracks = BuildMuxTracksForTitle(
                    item.MuxFilePath,
                    item.MuxSourceInfo,
                    item.OriginalTsInfo,
                    item.MediaInfo,
                    item.OriginalSource,
                    options);

                (int mplsOffset, int m2tsOffset) = i == 0 ? (0, 0) : GetNextBdmvOffsets(bdmvDir);
                var muxOpts = new TsMuxerBluRayMuxOptions
                {
                    VolumeLabel = options.VolumeName,
                    TargetDisc = options.TargetDisc,
                    AutoChaptersMinutes = 5,
                    MplsOffset = mplsOffset,
                    M2tsOffset = m2tsOffset,
                    EnforceDiscSizeLimit = true
                };

                string metaContent = TsMuxerService.BuildMetaContent(tracks, muxOpts);
                string target = singleTitleDirectIso ? outputIsoPath! : bdmvDir;
                int localIdx = i;

                var muxProgress = new Progress<double>(frac =>
                {
                    double totalFrac = (localIdx + Math.Clamp(frac, 0.0, 1.0)) / muxInputs.Count;
                    int pct = muxRangeStart + (int)Math.Clamp(Math.Round(totalFrac * muxRangeSpan), 0, muxRangeSpan);
                    progress?.Report(new BurnProgress(
                        BurnPhase.Preparing,
                        pct,
                        CurrentTrack: localIdx + 1,
                        TotalTracks: muxInputs.Count,
                        Message: $"Muxing Blu-ray title {localIdx + 1}/{muxInputs.Count} with tsMuxeR... {(int)Math.Round(frac * 100)}%"));
                });

                await TsMuxerService.RunMuxAsync(
                    metaContent,
                    target,
                    p => ((IProgress<double>)muxProgress).Report(p),
                    token).ConfigureAwait(false);
            }

            if (singleTitleDirectIso)
            {
                progress?.Report(new BurnProgress(
                    BurnPhase.Completed,
                    100,
                    Message: "Blu-ray Video ISO created successfully."));
                return;
            }

            // Step 3 (80..100%): Wrap multi-title BDMV into ISO or burn BDMV disc via BluRayVideoBurner.
            var burner = new BluRayVideoBurner();
            lock (_cancelLock)
            {
                _activeBurner = burner;
            }

            var burnOptions = new BluRayVideoBurnOptions
            {
                Drive = options.Drive,
                BdmvDirectory = bdmvDir,
                VolumeName = options.VolumeName,
                TargetDisc = options.TargetDisc,
                WriteSpeedKBps = options.WriteSpeedKBps,
                KeepExtraFiles = false,
                VerifyData = options.VerifyAfterBurn,
                EjectAfterBurn = options.EjectAfterBurn
            };

            var burnProgress = new Progress<BurnProgress>(p =>
            {
                int mappedPct = p.Phase == BurnPhase.Completed
                    ? 100
                    : 80 + (int)Math.Clamp(Math.Round(p.Percent * 0.20), 0, 20);
                progress?.Report(p with { Percent = mappedPct });
            });

            if (outputIsoPath is not null)
            {
                await burner.SaveIsoAsync(burnOptions, outputIsoPath, burnProgress, token).ConfigureAwait(false);
            }
            else
            {
                await burner.BurnAsync(burnOptions, burnProgress, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            if (outputIsoPath is not null)
                TryDeleteFile(outputIsoPath);
            progress?.Report(new BurnProgress(BurnPhase.Cancelled, 0, Message: "Video Blu-ray authoring cancelled."));
            throw;
        }
        finally
        {
            lock (_cancelLock)
            {
                _activeBurner = null;
                if (ReferenceEquals(_internalCts, linkedCts))
                    _internalCts = null;
            }

            TryDeleteDirectory(workDir);
        }
    }

    internal static IReadOnlyList<TsMuxerInputTrack> BuildMuxTracksForTitle(
        string muxFilePath,
        TsMuxerSourceInfo muxSourceInfo,
        TsMuxerSourceInfo originalTsInfo,
        DvdMediaInfo mediaInfo,
        DvdSourceVideo originalSource,
        BluRayAuthoringOptions options)
    {
        var tracks = new List<TsMuxerInputTrack>();

        TsMuxerTrackInfo? video = muxSourceInfo.Tracks.FirstOrDefault(t => t.Kind == "video")
            ?? throw new InvalidOperationException($"No video track detected in '{Path.GetFileName(muxFilePath)}'.");
        bool isH264 = string.Equals(video.Codec, "V_MPEG4/ISO/AVC", StringComparison.OrdinalIgnoreCase);
        string? detectedFps = ExtractFrameRateToken(video.Info);

        tracks.Add(new TsMuxerInputTrack(
            video.Codec,
            muxFilePath,
            TrackId: video.Id,
            Language: video.Language,
            IsH264: isH264));

        var audioList = muxSourceInfo.Tracks
            .Where(t => string.Equals(t.Kind, "audio", StringComparison.OrdinalIgnoreCase))
            .Where(t => BluRayMediaProber.IsBluRayNativeAudioCodec(t.Codec))
            .Take(options.AudioSelection == DvdAudioSelection.AllTracks ? 8 : 1)
            .ToList();

        foreach (TsMuxerTrackInfo aud in audioList)
        {
            string? lang = string.IsNullOrWhiteSpace(aud.Language) ||
                           string.Equals(aud.Language, "und", StringComparison.OrdinalIgnoreCase)
                ? "eng"
                : aud.Language;
            tracks.Add(new TsMuxerInputTrack(
                aud.Codec,
                muxFilePath,
                TrackId: aud.Id,
                Language: lang,
                DelayMs: aud.DelayMs));
        }

        if (options.SubtitleMode == DvdSubtitleMode.ExternalSrt &&
            !string.IsNullOrWhiteSpace(originalSource.ExternalSrtPath) &&
            File.Exists(originalSource.ExternalSrtPath))
        {
            tracks.Add(new TsMuxerInputTrack(
                "S_TEXT/UTF8",
                originalSource.ExternalSrtPath,
                Language: "eng",
                Fps: detectedFps,
                IsSubtitleText: true,
                VideoWidth: mediaInfo.Width > 0 ? mediaInfo.Width : 1920,
                VideoHeight: mediaInfo.Height > 0 ? mediaInfo.Height : 1080));
        }
        else if (options.SubtitleMode == DvdSubtitleMode.Embedded)
        {
            TsMuxerTrackInfo? embeddedSub = originalTsInfo.Tracks
                .FirstOrDefault(t => string.Equals(t.Kind, "subtitle", StringComparison.OrdinalIgnoreCase) &&
                                     (t.Codec is "S_HDMV/PGS" or "S_TEXT/UTF8"));
            if (embeddedSub is not null)
            {
                bool isText = string.Equals(embeddedSub.Codec, "S_TEXT/UTF8", StringComparison.OrdinalIgnoreCase);
                string subLang = string.IsNullOrWhiteSpace(embeddedSub.Language) ||
                                 string.Equals(embeddedSub.Language, "und", StringComparison.OrdinalIgnoreCase)
                    ? "eng"
                    : embeddedSub.Language;
                tracks.Add(new TsMuxerInputTrack(
                    embeddedSub.Codec,
                    originalSource.FilePath,
                    TrackId: embeddedSub.Id,
                    Language: subLang,
                    Fps: isText ? detectedFps : null,
                    IsSubtitleText: isText,
                    VideoWidth: mediaInfo.Width > 0 ? mediaInfo.Width : 1920,
                    VideoHeight: mediaInfo.Height > 0 ? mediaInfo.Height : 1080));
            }
        }

        return tracks;
    }

    private static string? ExtractFrameRateToken(string? trackInfo)
    {
        if (string.IsNullOrWhiteSpace(trackInfo))
            return null;

        int idx = trackInfo.IndexOf("Frame rate:", StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return null;

        string tail = trackInfo[(idx + 11)..].Trim();
        string token = tail.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        return double.TryParse(token, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _)
            ? token
            : null;
    }

    private static (int MplsOffset, int M2tsOffset) GetNextBdmvOffsets(string bdmvRoot)
    {
        int nextMpls = GetNextNumericIndex(Path.Combine(bdmvRoot, "BDMV", "PLAYLIST"), "*.mpls");
        int nextM2ts = GetNextNumericIndex(Path.Combine(bdmvRoot, "BDMV", "STREAM"), "*.m2ts");
        return (Math.Max(1, nextMpls), Math.Max(1, nextM2ts));
    }

    private static int GetNextNumericIndex(string folder, string pattern)
    {
        if (!Directory.Exists(folder))
            return 0;

        int maxIdx = -1;
        foreach (string file in Directory.GetFiles(folder, pattern))
        {
            string stem = Path.GetFileNameWithoutExtension(file);
            if (int.TryParse(stem, out int idx) && idx > maxIdx)
                maxIdx = idx;
        }

        return maxIdx + 1;
    }

    private static DvdMediaInfo BuildFallbackMediaInfo(TsMuxerSourceInfo tsInfo)
    {
        TsMuxerTrackInfo? vid = tsInfo.Tracks.FirstOrDefault(t => t.Kind == "video");
        int width = 1920, height = 1080;
        if (vid is not null)
        {
            int resIdx = vid.Info.IndexOf("Resolution:", StringComparison.OrdinalIgnoreCase);
            if (resIdx >= 0)
            {
                string tail = vid.Info[(resIdx + 11)..].Trim();
                string token = tail.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                string[] parts = token.TrimEnd('p', 'i').Split(':');
                if (parts.Length == 2 &&
                    int.TryParse(parts[0], out int w) &&
                    int.TryParse(parts[1], out int h))
                {
                    width = w;
                    height = h;
                }
            }
        }

        return new DvdMediaInfo(
            tsInfo.SourcePath,
            tsInfo.Duration,
            width,
            height,
            height > 0 ? (double)width / height : 16.0 / 9.0,
            tsInfo.Tracks.Count(t => t.Kind == "audio"),
            tsInfo.Tracks.Count(t => t.Kind == "subtitle"),
            $"{width}×{height}");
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
            // Best-effort cleanup.
        }
    }

    private static void TryDeleteFile(string path)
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
